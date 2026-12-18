using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Channels;

const long MaxInput = 20_000_000;
const int QueueCapacity = 8;
var token = Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN")?.Trim();
if (string.IsNullOrEmpty(token))
{
    Console.Error.WriteLine("Задайте TELEGRAM_BOT_TOKEN в переменных окружения.");
    return 1;
}
var workerUrl = (Environment.GetEnvironmentVariable("WORKER_URL") ?? "http://127.0.0.1:8765").TrimEnd('/');
if (!Uri.TryCreate(workerUrl, UriKind.Absolute, out var workerUri) ||
    workerUri.Scheme != "http" || !workerUri.IsLoopback)
{
    Console.Error.WriteLine("WORKER_URL должен быть локальным HTTP-адресом (127.0.0.1 или localhost).");
    return 1;
}
using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
var ct = shutdown.Token;
using var telegramHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
    { Timeout = TimeSpan.FromSeconds(90) };
var timeoutSetting = Environment.GetEnvironmentVariable("WORKER_TIMEOUT_MINUTES") ?? "30";
if (!int.TryParse(timeoutSetting, out var workerTimeout) || workerTimeout <= 0)
{
    Console.Error.WriteLine("WORKER_TIMEOUT_MINUTES должен быть положительным целым числом.");
    return 1;
}
using var workerHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    { Timeout = TimeSpan.FromMinutes(workerTimeout) };
var api = new TelegramApi(telegramHttp, token);
var queue = Channel.CreateBounded<MediaJob>(new BoundedChannelOptions(QueueCapacity)
    { FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = true });
var inProgress = new ConcurrentDictionary<long, byte>();
InlineStickerStore history;
bool inlineEnabled;
string botUsername;

try
{
    var me = await api.Call("getMe", new { }, ct);
    botUsername = me.GetProperty("username").GetString()!;
    long botId = me.GetProperty("id").GetInt64();
    var historyRoot = Environment.GetEnvironmentVariable("INLINE_HISTORY_DIR") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TelegramStickerGen");
    history = new InlineStickerStore(Path.Combine(historyRoot, botId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    if (me.TryGetProperty("supports_guest_queries", out var supportsGuest) && supportsGuest.GetBoolean())
    {
        try
        {
            await api.Call("setMySettings", new { supports_guest_queries = false }, ct);
        }
        catch (TelegramException)
        {
            Console.WriteLine("Не удалось выключить Guest Mode автоматически. Отключите его в настройках @BotFather.");
        }
    }
    inlineEnabled = me.TryGetProperty("supports_inline_queries", out var supportsInline) && supportsInline.GetBoolean();
    if (!inlineEnabled)
    {
        try
        {
            await api.Call("setMySettings", new { supports_inline_queries = true, inline_query_placeholder = "Ваши стикеры" }, ct);
            inlineEnabled = true;
        }
        catch (TelegramException)
        {
            Console.WriteLine("Включите Inline Mode командой /setinline в @BotFather и перезапустите бота.");
        }
    }
    Console.WriteLine($"Запущен @{botUsername}. Worker: {workerUrl}. Inline: {(inlineEnabled ? "включён" : "выключен")}.");
}
catch (Exception ex)
{
    // Do not log request URIs: they contain the bot token.
    Console.Error.WriteLine($"Не удалось подключиться к Telegram ({ex.GetType().Name}). Проверьте токен и сеть.");
    return 1;
}

var consumer = Consume();
long offset = 0;
try
{
    while (!ct.IsCancellationRequested)
    {
        try
        {
            var updates = await api.Call("getUpdates", new { offset, timeout = 30, allowed_updates = new[] { "message", "inline_query" } }, ct);
            foreach (var update in updates.EnumerateArray())
            {
                offset = update.GetProperty("update_id").GetInt64() + 1;
                try
                {
                    if (update.TryGetProperty("message", out var message)) await Handle(message);
                    else if (update.TryGetProperty("inline_query", out var query)) await HandleInline(query);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                { Console.Error.WriteLine($"Ошибка update: {ex.GetType().Name}"); }
            }
        }
        catch (TelegramException ex) when (ex.Code == 409)
        {
            Console.Error.WriteLine("Telegram 409: отключите webhook или второй экземпляр бота.");
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            int backoff = ex is TelegramException te ? Math.Clamp(te.RetryAfter, 2, 60) : 3;
            Console.Error.WriteLine($"Ошибка polling: {ex.GetType().Name}; повтор через {backoff} сек.");
            await Task.Delay(TimeSpan.FromSeconds(backoff), ct);
        }
    }
}
catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
finally
{
    queue.Writer.TryComplete();
    try { await consumer; } catch (OperationCanceledException) { }
}
return 0;

async Task Handle(JsonElement message)
{
    var chat = message.GetProperty("chat");
    if (!message.TryGetProperty("from", out var sender) ||
        (sender.TryGetProperty("is_bot", out var isBot) && isBot.GetBoolean())) return;
    long chatId = chat.GetProperty("id").GetInt64();
    long userId = sender.GetProperty("id").GetInt64();
    if (chat.GetProperty("type").GetString() != "private")
    {
        if (!IsAddressedToBot(message)) return;
        var groupJob = MediaJob.ParseInvocation(message, chatId, userId);
        if (groupJob is null)
        {
            await api.Message(chatId, $"Ответьте на фото или видео командой /sticker@{botUsername}.", ct);
            return;
        }
        await Enqueue(groupJob);
        return;
    }
    string command = message.TryGetProperty("text", out var text) ? (text.GetString() ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "" : "";
    if (command == "/id") { await api.Message(chatId, $"Ваш Telegram ID: {userId}", ct); return; }
    if (command is "/start" or "/help")
    {
        await api.Message(chatId, "Отправьте фото, видео, GIF или видеосообщение. Я удалю фон и верну стикер.\n" +
            "Подойдут также фото и видео, пересланные из других чатов.\n" +
            "Видео: первые 3 секунды, без звука. Максимальный входной размер — 20 МБ.\n" +
            "Укажите в подписи к видео число от 1 до 30, чтобы выбрать FPS стикера (например, 30).\n" +
            "Для фото без сжатия отправляйте его как файл.\n" +
            $"Готовые стикеры можно отправлять из любого чата через @{botUsername}.\n" +
            $"В группе, куда добавлен бот, ответьте на медиа командой /sticker@{botUsername}.", ct);
        return;
    }
    var job = command == "/sticker" || IsAddressedToBot(message)
        ? MediaJob.ParseInvocation(message, chatId, userId)
        : MediaJob.Parse(message, chatId, userId);
    if (job is null)
    {
        await api.Message(chatId, "Пришлите фото (JPG, PNG, WEBP) или видео (MP4, MOV, WEBM, GIF).", ct); return;
    }
    await Enqueue(job);
}

bool IsAddressedToBot(JsonElement message)
{
    string text = message.TryGetProperty("text", out var value) ? value.GetString() ?? "" :
        message.TryGetProperty("caption", out var caption) ? caption.GetString() ?? "" : "";
    return text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .Any(word => word.TrimEnd('.', ',', '!', '?', ':', ';').Equals($"@{botUsername}", StringComparison.OrdinalIgnoreCase) ||
                     word.Equals($"/sticker@{botUsername}", StringComparison.OrdinalIgnoreCase));
}

async Task Enqueue(MediaJob job)
{
    if (job.TargetFps is < 1 or > 30)
    { await api.Message(job.Chat, "Укажите целое число FPS от 1 до 30 в подписи к видео.", ct); return; }
    if (job.Size > MaxInput) { await api.Message(job.Chat, "Максимальный размер файла — 20 МБ.", ct); return; }
    if (!inProgress.TryAdd(job.User, 0))
    { await api.Message(job.Chat, "Ваш предыдущий файл ещё обрабатывается. Подождите немного.", ct); return; }
    try
    {
        string fpsInfo = job.TargetFps is int fps ? $", {fps} FPS" : "";
        await api.Message(job.Chat, job.Video ? $"Готовлю видеостикер (первые 3 секунды{fpsInfo})…" : "Готовлю стикер…", ct);
        if (!queue.Writer.TryWrite(job))
        {
            inProgress.TryRemove(job.User, out _);
            await api.Message(job.Chat, "Очередь заполнена. Попробуйте чуть позже.", ct);
        }
    }
    catch
    {
        inProgress.TryRemove(job.User, out _);
        throw;
    }
}

async Task HandleInline(JsonElement query)
{
    string queryId = query.GetProperty("id").GetString()!;
    long userId = query.GetProperty("from").GetProperty("id").GetInt64();
    var text = query.GetProperty("query").GetString()?.Trim() ?? "";
    InlineSticker[] stickers;
    try { stickers = history.Get(userId, text); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
    {
        Console.Error.WriteLine($"Не удалось прочитать историю стикеров ({ex.GetType().Name}).");
        stickers = [];
    }
    await api.AnswerInline(queryId, stickers, ct);
}

async Task Consume()
{
    await foreach (var job in queue.Reader.ReadAllAsync(ct))
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var input = Path.Combine(Path.GetTempPath(), $"tg-sticker-{Guid.NewGuid():N}.bin");
        try
        {
            await api.Download(job.FileId, input, MaxInput, ct);
            await using var stream = File.OpenRead(input);
            using var content = new StreamContent(stream);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            string url = $"{workerUrl}/v1/sticker/{(job.Video ? "video" : "photo")}";
            if (job.TargetFps is int fps) url += $"?fps={fps}";
            using var response = await workerHttp.PostAsync(url, content, ct);
            if (!response.IsSuccessStatusCode)
            {
                string error = "Не удалось удалить фон. Попробуйте другой файл.";
                if ((int)response.StatusCode == 422)
                {
                    using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                    if (json.RootElement.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String)
                        error = detail.GetString()!;
                }
                else if ((int)response.StatusCode is 429 or 503)
                    error = "Сервис обработки занят или недоступен. Попробуйте позже.";
                throw new InputException(error);
            }
            int cap = job.Video ? 256_000 : 512_000;
            string expectedMime = job.Video ? "video/webm" : "image/webp";
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (response.Content.Headers.ContentType?.MediaType != expectedMime || bytes.Length == 0 || bytes.Length > cap)
                throw new InputException("Сервис обработки вернул некорректный стикер.");
            var sticker = await api.SendSticker(job.Chat, job.MessageId, bytes, job.Video, inlineEnabled, ct);
            try { history.Add(job.User, sticker); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Console.Error.WriteLine($"Не удалось сохранить стикер в истории ({ex.GetType().Name}).");
                await api.Message(job.Chat, "Стикер отправлен, но сохранить его для inline-режима не удалось.", ct);
            }
            Console.WriteLine($"Готово: {(job.Video ? "video" : "photo")}, {bytes.Length} bytes, {timer.Elapsed.TotalSeconds:F2}s");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Ошибка задания: {ex.GetType().Name}");
            try
            {
                await api.Message(job.Chat, ex is InputException ? ex.Message :
                    "Обработка не удалась. Попробуйте другой файл или повторите запрос позже.", ct);
            }
            catch (Exception report) when (!ct.IsCancellationRequested)
            { Console.Error.WriteLine($"Не удалось сообщить об ошибке: {report.GetType().Name}"); }
        }
        finally
        {
            try { File.Delete(input); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            inProgress.TryRemove(job.User, out _);
        }
    }
}
