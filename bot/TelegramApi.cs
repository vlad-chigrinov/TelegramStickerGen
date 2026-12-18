using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Globalization;
using System.Text.Json;

sealed class TelegramException(string method, int code, int retryAfter = 0)
    : Exception($"Telegram {method}: error {code}")
{
    public int Code { get; } = code;
    public int RetryAfter { get; } = retryAfter;
}

// Direct Bot API: no third-party NuGet packages required.
sealed class TelegramApi(HttpClient http, string token)
{
    private string Method(string name) => $"https://api.telegram.org/bot{token}/{name}";
    public async Task<JsonElement> Call(string method, object arguments, CancellationToken ct)
    {
        using var content = JsonContent.Create(arguments);
        using var response = await http.PostAsync(Method(method), content, ct);
        return await Unpack(method, response, ct);
    }
    private static async Task<JsonElement> Unpack(string method, HttpResponseMessage response, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        var root = doc.RootElement;
        if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
        {
            int code = root.TryGetProperty("error_code", out var c) && c.TryGetInt32(out int n) ? n : (int)response.StatusCode;
            int retry = root.TryGetProperty("parameters", out var p) && p.TryGetProperty("retry_after", out var r)
                && r.TryGetInt32(out int seconds) ? seconds : 0;
            throw new TelegramException(method, code, retry);
        }
        return root.GetProperty("result").Clone();
    }
    public Task<JsonElement> Message(long chat, string text, CancellationToken ct) =>
        Call("sendMessage", new { chat_id = chat, text }, ct);

    public async Task<int> SendPreview(long chat, int replyTo, byte[] result, bool video, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(chat.ToString(CultureInfo.InvariantCulture)), "chat_id");
        form.Add(new StringContent(JsonSerializer.Serialize(new { message_id = replyTo, allow_sending_without_reply = true })), "reply_parameters");
        form.Add(new StringContent((video ? "Предпросмотр первого кадра.\n" : "") +
            "Агрессивность удаления фона:\n1 — щадящая\n2 — умеренная\n3 — высокая\n4 — максимальная\n\n" +
            "X — объект не найден. Ответьте числом от 1 до 4 на эту картинку в течение 15 минут."), "caption");
        using var photo = new ByteArrayContent(result);
        photo.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(photo, "photo", "preview.jpg");
        using var response = await http.PostAsync(Method("sendPhoto"), form, ct);
        var sent = await Unpack("sendPhoto", response, ct);
        return sent.GetProperty("message_id").GetInt32();
    }

    public Task<JsonElement> AnswerInline(string queryId, IEnumerable<InlineSticker> stickers, CancellationToken ct) =>
        Call("answerInlineQuery", new
        {
            inline_query_id = queryId,
            results = stickers.Select(sticker => new { type = "sticker", id = sticker.Id, sticker_file_id = sticker.FileId }).ToArray(),
            is_personal = true,
            cache_time = 0,
            button = new { text = "Создать новый стикер", start_parameter = "create" }
        }, ct);

    public async Task Download(string fileId, string destination, long limit, CancellationToken ct)
    {
        var file = await Call("getFile", new { file_id = fileId }, ct);
        if (file.TryGetProperty("file_size", out var len) && len.GetInt64() > limit)
            throw new InputException("Файл слишком большой. Максимум 20 МБ.");
        var filePath = file.GetProperty("file_path").GetString()!;
        // Telegram supplies this path; preserve separators, escape path segments.
        var escaped = string.Join("/", filePath.Split('/').Select(Uri.EscapeDataString));
        using var response = await http.GetAsync($"https://api.telegram.org/file/bot{token}/{escaped}",
                                                  HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > limit)
            throw new InputException("Файл слишком большой. Максимум 20 МБ.");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = File.Create(destination);
        byte[] buffer = new byte[65536];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) != 0)
        {
            total += read;
            if (total > limit) throw new InputException("Файл слишком большой. Максимум 20 МБ.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }

    public async Task<InlineSticker> SendSticker(long chat, int replyTo, byte[] result, bool video, bool inlineEnabled, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(chat.ToString(CultureInfo.InvariantCulture)), "chat_id");
        form.Add(new StringContent(JsonSerializer.Serialize(new { message_id = replyTo, allow_sending_without_reply = true })), "reply_parameters");
        if (inlineEnabled)
            form.Add(new StringContent(JsonSerializer.Serialize(new
            {
                inline_keyboard = new[] { new[] { new { text = "Отправить в другой чат", switch_inline_query = "" } } }
            })), "reply_markup");
        using var sticker = new ByteArrayContent(result);
        sticker.Headers.ContentType = new MediaTypeHeaderValue(video ? "video/webm" : "image/webp");
        form.Add(sticker, "sticker", video ? "sticker.webm" : "sticker.webp");
        using var response = await http.PostAsync(Method("sendSticker"), form, ct);
        var sent = await Unpack("sendSticker", response, ct);
        var media = sent.GetProperty("sticker");
        return new InlineSticker(Guid.NewGuid().ToString("N"), media.GetProperty("file_id").GetString()!,
            media.GetProperty("file_unique_id").GetString()!, video);
    }
}
sealed class InputException(string message) : Exception(message);
