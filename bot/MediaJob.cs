using System.Text.Json;

sealed record MediaJob(long Chat, long User, int MessageId, string FileId, bool Video, long Size)
{
    private static readonly HashSet<string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
        { "image/jpeg", "image/png", "image/webp", "image/bmp" };
    private static readonly HashSet<string> VideoTypes = new(StringComparer.OrdinalIgnoreCase)
        { "image/gif", "video/mp4", "video/webm", "video/quicktime", "video/x-matroska", "video/x-msvideo" };
    private static readonly HashSet<string> ImageExt = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp", ".bmp" };
    private static readonly HashSet<string> VideoExt = new(StringComparer.OrdinalIgnoreCase)
        { ".gif", ".mp4", ".mov", ".webm", ".mkv", ".avi", ".m4v" };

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
            media.TryGetProperty("file_size", out var s) ? s.GetInt64() : 0);
    }
}
