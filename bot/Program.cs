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
bool allowEveryone = Environment.GetEnvironmentVariable("ALLOW_EVERYONE") == "1";
var users = new HashSet<long>();
foreach (var entry in (Environment.GetEnvironmentVariable("ALLOWED_USER_IDS") ?? "")
         .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
{
    if (!long.TryParse(entry, out long id) || id <= 0)
    {
        Console.Error.WriteLine("ALLOWED_USER_IDS: перечислите числовые ID через запятую.");
        return 1;
    }
    users.Add(id);
}
using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
var ct = shutdown.Token;
using var telegramHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
    { Timeout = TimeSpan.FromSeconds(90) };
using var workerHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    { Timeout = TimeSpan.FromMinutes(8) };
var api = new TelegramApi(telegramHttp, token);
var queue = Channel.CreateBounded<MediaJob>(new BoundedChannelOptions(QueueCapacity)
    { FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = true });
var inProgress = new ConcurrentDictionary<long, byte>();

try
{
    var me = await api.Call("getMe", new { }, ct);
    Console.WriteLine($"Запущен @{me.GetProperty("username").GetString()}. GPU worker: {workerUrl}");
    if (!allowEveryone && users.Count == 0)
        Console.WriteLine("Доступ закрыт. Отправьте /id боту, добавьте ваш ID в ALLOWED_USER_IDS и перезапустите.");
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
            var updates = await api.Call("getUpdates", new { offset, timeout = 30, allowed_updates = new[] { "message" } }, ct);
            foreach (var update in updates.EnumerateArray())
            {
                offset = update.GetProperty("update_id").GetInt64() + 1;
                if (!update.TryGetProperty("message", out var message)) continue;
                try { await Handle(message); }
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
    if (chat.GetProperty("type").GetString() != "private" || !message.TryGetProperty("from", out var sender)) return;
    long chatId = chat.GetProperty("id").GetInt64();
    long userId = sender.GetProperty("id").GetInt64();
    string command = message.TryGetProperty("text", out var text) ? (text.GetString() ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "" : "";
    if (command == "/id") { await api.Message(chatId, $"Ваш Telegram ID: {userId}", ct); return; }
    if (!allowEveryone && !users.Contains(userId))
    {
        await api.Message(chatId, $"У вас пока нет доступа. Передайте владельцу ID: {userId}.", ct);
        return;
    }
    if (command is "/start" or "/help")
    {
        await api.Message(chatId, "Отправьте фото, видео, GIF или видеосообщение. Я удалю фон и верну стикер.\n" +
            "Видео: первые 3 секунды, без звука. Максимальный входной размер — 20 МБ.\n" +
            "Для фото без сжатия отправляйте его как файл.", ct);
        return;
    }
    var job = MediaJob.Parse(message, chatId, userId);
    if (job is null)
    {
        await api.Message(chatId, "Пришлите фото (JPG, PNG, WEBP) или видео (MP4, MOV, WEBM, GIF).", ct); return;
    }
    if (job.Size > MaxInput) { await api.Message(chatId, "Максимальный размер файла — 20 МБ.", ct); return; }
    if (!inProgress.TryAdd(userId, 0))
    { await api.Message(chatId, "Ваш предыдущий файл ещё обрабатывается. Подождите немного.", ct); return; }
    try
    {
        await api.Message(chatId, job.Video ? "Готовлю видеостикер (первые 3 секунды)…" : "Готовлю стикер…", ct);
        if (!queue.Writer.TryWrite(job))
        {
            inProgress.TryRemove(userId, out _);
            await api.Message(chatId, "Очередь заполнена. Попробуйте чуть позже.", ct);
        }
    }
    catch
    {
        inProgress.TryRemove(userId, out _);
        throw;
    }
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
            using var response = await workerHttp.PostAsync($"{workerUrl}/v1/sticker/{(job.Video ? "video" : "photo")}", content, ct);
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
                    error = "GPU-сервис занят или недоступен. Попробуйте позже.";
                throw new InputException(error);
            }
            int cap = job.Video ? 256_000 : 512_000;
            string expectedMime = job.Video ? "video/webm" : "image/webp";
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (response.Content.Headers.ContentType?.MediaType != expectedMime || bytes.Length == 0 || bytes.Length > cap)
                throw new InputException("GPU-сервис вернул некорректный стикер.");
            await api.SendSticker(job.Chat, job.MessageId, bytes, job.Video, ct);
            Console.WriteLine($"Готово: {(job.Video ? "video" : "photo")}, {bytes.Length} bytes, {timer.Elapsed.TotalSeconds:F2}s");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Ошибка задания: {ex.GetType().Name}");
            try
            {
                await api.Message(job.Chat, ex is InputException ? ex.Message :
                    "Обработка не удалась. Проверьте доступность локального GPU-сервиса или попробуйте другой файл.", ct);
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
