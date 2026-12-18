using System.IO;

namespace Ts3Messenger.Services;

/// <summary>
/// Copies a folder's files once so a file that keeps growing (a live log) is sent
/// at the size it had when the user pressed send.
/// </summary>
internal static class FolderSendSnapshot
{
    public sealed record Staged(OutgoingBundle Bundle, string Root);

    public static async Task<Staged> StageAsync(OutgoingBundle source)
    {
        var root = Path.Combine(
            Path.GetTempPath(), "Ts3Messenger", "folder-send", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var items = new List<OutgoingItem>(source.Items.Count);
        try
        {
            foreach (var item in source.Items)
            {
                var dest = Path.Combine(root, item.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                var dir = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                await CopySharedAsync(item.LocalPath, dest);
                items.Add(new OutgoingItem
                {
                    LocalPath = dest,
                    RelativePath = item.RelativePath,
                    Size = new FileInfo(dest).Length,
                });
            }
        }
        catch
        {
            Delete(root);
            throw;
        }

        return new Staged(
            new OutgoingBundle
            {
                DisplayName = source.DisplayName,
                IsFolder = true,
                Items = items,
            },
            root);
    }

    public static void Delete(string root)
    {
        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"폴더 전송 사본 삭제 실패: {ex.Message}");
        }
    }

    private static async Task CopySharedAsync(string source, string dest)
    {
        await using var input = new FileStream(
            source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1024 * 128, useAsync: true);
        await using var output = new FileStream(
            dest, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 1024 * 128, useAsync: true);
        await input.CopyToAsync(output);
    }
}
