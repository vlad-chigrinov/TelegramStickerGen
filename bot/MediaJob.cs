using System.Text.Json;

sealed record MediaJob(long Chat, long User, int MessageId, string FileId, bool Video, long Size, int? TargetFps = null, int? Variant = null)
{
    private static readonly HashSet<string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
        { "image/jpeg", "image/png", "image/webp", "image/bmp" };
    private static readonly HashSet<string> VideoTypes = new(StringComparer.OrdinalIgnoreCase)
        { "image/gif", "video/mp4", "video/webm", "video/quicktime", "video/x-matroska", "video/x-msvideo" };
    private static readonly HashSet<string> ImageExt = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp", ".bmp" };
    private static readonly HashSet<string> VideoExt = new(StringComparer.OrdinalIgnoreCase)
        { ".gif", ".mp4", ".mov", ".webm", ".mkv", ".avi", ".m4v" };

    public static MediaJob? ParseInvocation(JsonElement message, long chat, long user)
    {
        var job = Parse(message, chat, user);
        if (job is null && message.TryGetProperty("reply_to_message", out var reply))
            job = Parse(reply, chat, user);
        return job is null ? null : job with
        {
            MessageId = message.GetProperty("message_id").GetInt32(),
            TargetFps = job.Video ? ParseFps(message) ?? job.TargetFps : null
        };
    }

    private static int? ParseFps(JsonElement message)
    {
        string text = message.TryGetProperty("caption", out var caption) ? caption.GetString() ?? "" :
            message.TryGetProperty("text", out var body) ? body.GetString() ?? "" : "";
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 2 && (words[0].StartsWith('@') || words[0].Equals("/sticker", StringComparison.OrdinalIgnoreCase) ||
            words[0].StartsWith("/sticker@", StringComparison.OrdinalIgnoreCase)))
            text = words[1];
        else
            text = text.Trim();
        if (int.TryParse(text, out int fps)) return fps;
        // An integer too large for Int32 is an invalid FPS, not an ordinary caption.
        return System.Text.RegularExpressions.Regex.IsMatch(text, @"^[+-]?[0-9]+$") ? 0 : null;
    }

    public static MediaJob? Parse(JsonElement message, long chat, long user)
    {
        JsonElement media;
        bool video;
        // The largest photo is the last one in Telegram's photo array (sort below for robustness).
        if (message.TryGetProperty("photo", out var photos) && photos.GetArrayLength() > 0)
        {
            media = photos.EnumerateArray().OrderByDescending(p =>
                p.GetProperty("width").GetInt64() * p.GetProperty("height").GetInt64()).First();
            video = false;
        }
        else if (message.TryGetProperty("animation", out media) || message.TryGetProperty("video", out media)
                 || message.TryGetProperty("video_note", out media))
            video = true;
        else if (message.TryGetProperty("document", out media))
        {
            string mime = media.TryGetProperty("mime_type", out var m) ? m.GetString() ?? "" : "";
            string ext = media.TryGetProperty("file_name", out var f) ? Path.GetExtension(f.GetString() ?? "") : "";
            // GIFs may be advertised as an image, but need temporal processing.
            if (VideoTypes.Contains(mime) || VideoExt.Contains(ext)) video = true;
            else if (ImageTypes.Contains(mime) || ImageExt.Contains(ext)) video = false;
            else return null;
        }
        else return null;
        return new(chat, user, message.GetProperty("message_id").GetInt32(),
            media.GetProperty("file_id").GetString()!, video,
            media.TryGetProperty("file_size", out var s) ? s.GetInt64() : 0,
            video ? ParseFps(message) : null);
    }
}
