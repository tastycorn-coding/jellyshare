using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyshare.Sync;

/// <summary>
/// Removes the subtitle files Jellyshare 0.2.x downloaded next to each .strm. Subtitles are now
/// listed inside the .strm and fetched only when picked (<see cref="StrmSubtitles"/>).
///
/// Only files named in a folder's .jellyshare-subtitles list are deleted: subtitles you or a
/// subtitle plugin put next to a .strm stay.
/// </summary>
public class SubtitleFiles
{
    /// <summary>The list of subtitle files earlier versions wrote in a folder.</summary>
    public const string ManifestFileName = ".jellyshare-subtitles";

    private readonly ILogger _logger;

    public SubtitleFiles(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>Deletes listed files under <paramref name="root"/>, then the lists. Returns how many files went.</summary>
    public int RemoveDownloaded(string root, ISet<string> changedFolders)
    {
        if (!Directory.Exists(root))
        {
            return 0;
        }

        var removed = 0;
        IEnumerable<string> manifests;
        try
        {
            manifests = Directory.EnumerateFiles(root, ManifestFileName, SearchOption.AllDirectories).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Jellyshare: could not look for old subtitle files in {Folder}", root);
            return 0;
        }

        foreach (var manifest in manifests)
        {
            var folder = Path.GetDirectoryName(manifest)!;
            try
            {
                foreach (var line in File.ReadAllLines(manifest))
                {
                    var tab = line.IndexOf('\t', StringComparison.Ordinal);
                    var relative = tab > 0 ? line[..tab] : string.Empty;

                    // Never follow a list entry out of its folder.
                    if (relative.Length == 0 || Path.IsPathRooted(relative) || relative.Split('/', '\\').Contains(".."))
                    {
                        continue;
                    }

                    var path = Path.Combine(folder, relative);
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                        removed++;
                        changedFolders.Add(Path.GetDirectoryName(path)!);
                    }
                }

                File.Delete(manifest);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Jellyshare: could not remove old subtitle files in {Folder}", folder);
            }
        }

        return removed;
    }
}
