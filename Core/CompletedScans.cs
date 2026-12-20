using System;
using System.Collections.Generic;
using System.IO;

namespace AeroSceneryNG.Core
{
    /// <summary>Finds already generated TTC tiles so the map can show them as a coverage overlay.</summary>
    public static class CompletedScans
    {
        public static HashSet<SelectionCell> Scan(string outputDirectory, SceneryTarget target)
        {
            var cells = new HashSet<SelectionCell>();
            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                return cells;
            }

            string root;
            try
            {
                root = Path.GetFullPath(outputDirectory);
            }
            catch
            {
                return cells;
            }

            var directories = new List<string>();
            if (target.WantsFs4())
            {
                directories.Add(Path.Combine(root, "fs4", "scenery", "images"));
            }

            if (target.WantsFsg())
            {
                string fsgRoot = Path.Combine(root, "fsg");
                if (Directory.Exists(fsgRoot))
                {
                    try
                    {
                        // FSG TMEs built by any version output TTCs under one of these three patterns:
                        //   1. dlc_scenery_<name>/scenery/images/       (current flat with map_09_ subfolders)
                        //   2. dlc_scenery_*/map_09_*/map_XX_*.ttc       (same folder, nested map_09_*)
                        //   2b. fsg_scenery_*_images/map_09_*/map_XX_*.ttc  (old prefixed root)
                        // Enumerate each pattern and add the scenery/images folder if it exists.
                        // Pattern 1: current flat with map_09_ subfolders.
                        foreach (string scenery in Directory.EnumerateDirectories(fsgRoot, "dlc_scenery_*"))
                        {
                            string flat = Path.Combine(scenery, "scenery", "images");
                            if (Directory.Exists(flat))
                            {
                                // Also check for map_09_* subfolders within this images folder
                                foreach (string m09 in Directory.GetDirectories(flat, "map_09_*", SearchOption.TopDirectoryOnly))
                                {
                                    string li = Path.Combine(m09, "images");
                                    if (Directory.Exists(li)) directories.Add(li);
                                }
                                directories.Add(flat);
                            }
                        }
                        // Pattern 2: nested map_09_* under dlc_scenery_*.
                        foreach (string scenery in Directory.EnumerateDirectories(fsgRoot, "dlc_scenery_*"))
                        {
                            foreach (string legacyDir in Directory.EnumerateDirectories(scenery, "map_09_*", SearchOption.AllDirectories))
                            {
                                string limages = Path.Combine(legacyDir, "scenery", "images");
                                if (Directory.Exists(limages)) directories.Add(limages);
                            }
                        }
                        // Pattern 2b: old prefixed root with nested map_09_*
                        foreach (string sdi in Directory.EnumerateDirectories(fsgRoot, "fsg_scenery_*_images"))
                        {
                            foreach (string ld2 in Directory.GetDirectories(sdi, "map_09_*", SearchOption.AllDirectories))
                            {
                                string limages2 = Path.Combine(ld2, "scenery", "images");
                                if (Directory.Exists(limages2)) directories.Add(limages2);
                            }
                        }
                    }
                    catch (IOException) { }
                }
            }

            // Old/legacy flat output layout.
            directories.Add(Path.Combine(root, "scenery", "images"));

            foreach (string directory in directories)
            {
                if (!Directory.Exists(directory))
                {
                    continue;
                }

                try
                {
                    foreach (string file in Directory.EnumerateFiles(directory, "map_*.ttc",
                                 SearchOption.AllDirectories))
                    {
                        if (TileSelection.TryParseTtcName(file, out int parsedLevel, out int gridX, out int gridY) &&
                            parsedLevel >= 0 && parsedLevel <= Afs2Grid.MaxLevel)
                        {
                            cells.Add(new SelectionCell(parsedLevel, gridX, gridY));
                        }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            return cells;
        }
    }
}
