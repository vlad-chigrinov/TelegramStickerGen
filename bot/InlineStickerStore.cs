using System.Globalization;
using System.Text.Json;

sealed record InlineSticker(string Id, string FileId, string UniqueId, bool Video);

// Store only Telegram identifiers, separately for each user and each bot.
sealed class InlineStickerStore(string directory)
{
    private const int MaxHistory = 50;
    private readonly object gate = new();

    public InlineSticker[] Get(long userId, string query)
    {
        lock (gate)
        {
            var stickers = Read(userId);
            return query.ToLowerInvariant() switch
            {
                "фото" or "photo" => stickers.Where(sticker => !sticker.Video).ToArray(),
                "видео" or "video" => stickers.Where(sticker => sticker.Video).ToArray(),
                _ => stickers.ToArray()
            };
        }
    }

    public void Add(long userId, InlineSticker sticker)
    {
        lock (gate)
        {
            var stickers = Read(userId);
            stickers.RemoveAll(item => item.UniqueId == sticker.UniqueId);
            stickers.Insert(0, sticker);
            if (stickers.Count > MaxHistory)
                stickers.RemoveRange(MaxHistory, stickers.Count - MaxHistory);

            Directory.CreateDirectory(directory);
            string path = FilePath(userId);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(stickers));
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    private string FilePath(long userId) => Path.Combine(directory, userId.ToString(CultureInfo.InvariantCulture) + ".json");

    private List<InlineSticker> Read(long userId)
    {
        string path = FilePath(userId);
        if (!File.Exists(path)) return [];
        return JsonSerializer.Deserialize<List<InlineSticker>>(File.ReadAllText(path)) ?? [];
    }
}
