using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace AeroSceneryNG.Core
{
    /// <summary>
    /// Packages the FSG scenery folder into the <c>.tme</c> file the mobile simulator imports.
    ///
    /// A working scenery TME is a plain, stored (uncompressed) ZIP. Its internal root
    /// matches the TME file name without the extension, and it contains an explicit
    /// <c>scenery/images/</c> directory tree. The standard DLC example
    /// <c>dlc_scenery_test.tme</c> uses exactly that layout.
    /// </summary>
    public static class TmePackager
    {
        /// <summary>
        /// Zips <paramref name="imagesDirectory"/> (a <c>dlc_scenery_x</c> folder) into
        /// <paramref name="tmePath"/>, using the TME base name as the ZIP root.
        /// If <paramref name="files"/> is supplied, only those TTC files are packaged.
        /// </summary>
        public static long PackImages(string imagesDirectory, string tmePath, IEnumerable<string> files = null)
        {
            if (string.IsNullOrEmpty(imagesDirectory) || !Directory.Exists(imagesDirectory))
                throw new DirectoryNotFoundException("找不到 FSG 影像目录：" + imagesDirectory);

            string rootName = Path.GetFileNameWithoutExtension(tmePath);
            if (string.IsNullOrEmpty(rootName))
                rootName = Path.GetFileName(imagesDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

            string fullRoot = Path.GetFullPath(imagesDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

            List<string> selected = files == null
                ? Directory.EnumerateFiles(imagesDirectory, "*.ttc", SearchOption.AllDirectories).ToList()
                : files.Where(f => !string.IsNullOrWhiteSpace(f) && File.Exists(f))
                       .Select(Path.GetFullPath)
                       .Where(f => f.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                       .Distinct(StringComparer.OrdinalIgnoreCase)
                       .ToList();

            Directory.CreateDirectory(Path.GetDirectoryName(tmePath));
            if (File.Exists(tmePath)) File.Delete(tmePath);

            using (ZipArchive zip = ZipFile.Open(tmePath, ZipArchiveMode.Create))
            {
                // FSG expects these directory records to exist, even though ZIP readers
                // can synthesize them from the file paths.
                zip.CreateEntry(rootName + "/", CompressionLevel.NoCompression);
                zip.CreateEntry(rootName + "/scenery/", CompressionLevel.NoCompression);
                zip.CreateEntry(rootName + "/scenery/images/", CompressionLevel.NoCompression);

                foreach (string file in selected.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    // The working FSG DLC sample stores every TTC flat under
                    // <root>/scenery/images/<name>.ttc, with no map_09_* subfolders.
                    string entryName = rootName + "/scenery/images/" + Path.GetFileName(file);
                    ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.NoCompression);
                    entry.LastWriteTime = File.GetLastWriteTime(file);
                    using (Stream target = entry.Open())
                    using (FileStream source = File.OpenRead(file))
                    {
                        source.CopyTo(target, 81920);
                    }
                }
            }

            return new FileInfo(tmePath).Length;
        }
    }
}
