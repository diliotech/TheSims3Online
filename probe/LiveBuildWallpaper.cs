#if NATIVE_BUILD_TRACE
using System;
using System.Collections.Generic;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const int SurfaceWallpaper = 5;
        private const uint WallpaperStart = 25, WallpaperPoll = 26, WallpaperRead = 27, WallpaperApply = 28;
        private static readonly Dictionary<ulong, SurfaceCell> sWallpaperEdits = new Dictionary<ulong, SurfaceCell>();
        private static bool sWallpaperReady;

        private static void ResetWallpaperEditor()
        {
            sWallpaperReady = false;
            sWallpaperEdits.Clear();
        }

        private static bool EnsureWallpaperHooks(ulong lot)
        {
            if (!sWallpaperReady)
                sWallpaperReady = SurfaceRequest(WallpaperStart, ref lot, SurfaceWallpaper, null, null) == 1;
            return sWallpaperReady;
        }

        private static void ReadWallpaperEdits()
        {
            if (!sWallpaperReady) return;
            var points = new byte[6];
            for (int i = 0; i < 8192; ++i)
            {
                ulong lot = 0;
                var cell = new SurfaceCell { Kind = SurfaceWallpaper };
                int result = SurfaceRequest(WallpaperPoll, ref lot, SurfaceWallpaper, points, cell.Words);
                if (result < 0)
                {
                    sWallpaperEdits.Clear();
                    Log("construction wallpaper capture overflow");
                }
                if (result <= 0) return;
                if (lot != sSurfaceLot || sSurfaceLot == 0) continue;
                Array.Copy(points, cell.Coords, 3);
                cell.Words[16] = points[3];
                cell.Words[17] = points[4];
                ulong key = (ulong)points[0] | ((ulong)points[1] << 8) | ((ulong)points[2] << 16) |
                    ((ulong)points[3] << 24) | ((ulong)points[4] << 32);
                if (!sWallpaperEdits.ContainsKey(key)) sWallpaperEdits.Add(key, cell);
            }
        }

        private static byte[] WallpaperPoints(SurfaceCell cell)
        {
            return new[] { cell.Coords[0], cell.Coords[1], cell.Coords[2],
                checked((byte)cell.Words[16]), checked((byte)cell.Words[17]), cell.Coords[2] };
        }

        private static int ReadWallpaper(ulong lot, SurfaceCell cell, uint[] words)
        {
            byte[] points = WallpaperPoints(cell);
            int status = SurfaceRequest(WallpaperRead, ref lot, SurfaceWallpaper, points, words);
            if (status == 1)
            {
                words[16] = points[3];
                words[17] = points[4];
            }
            return status;
        }

        private static void CollectPerimeterWallpapers(ulong lot, List<WallSegment> perimeter, List<SurfaceCell> changed, string structure)
        {
            if (perimeter.Count == 0 || !EnsureWallpaperHooks(lot)) return;
            var recipes = new Dictionary<string, FloorRecipe>();
            int faces = 0;
            foreach (WallSegment wall in perimeter)
            {
                if (!wall.Present) continue;
                for (int start = 0; start <= 3; start += 3)
                {
                    int end = 3 - start;
                    var cell = new SurfaceCell { Kind = SurfaceWallpaper };
                    for (int i = 0; i < 3; ++i) cell.Coords[i] = unchecked((byte)wall.Points[start + i]);
                    cell.Words[16] = unchecked((byte)wall.Points[end]);
                    cell.Words[17] = unchecked((byte)wall.Points[end + 1]);
                    if (ReadWallpaper(lot, cell, cell.Words) != 1) continue;
                    bool hasMaterial = false;
                    for (int i = 0; i < 16; ++i) hasMaterial |= cell.Words[i] != 0;
                    if (!hasMaterial) continue;
                    if (HasFloorRecipe(cell.Words))
                    {
                        string key = FloorRecipeKey(cell.Words, FloorPresetOffset);
                        FloorRecipe recipe;
                        if (!recipes.TryGetValue(key, out recipe))
                        {
                            recipe = ReadFloorRecipe(lot, cell.Words);
                            recipes.Add(key, recipe);
                            if (recipe == null) Log("construction " + structure + " wall recipe unavailable key=" + key);
                        }
                        // The original texture composites belong to the source process.
                        if (recipe == null) continue;
                        cell.CapturedRecipe = recipe;
                    }
                    changed.Add(cell);
                    ++faces;
                }
            }
            Log("construction confirmed " + structure + " wallpaper lot=" + lot + " faces=" + faces);
        }

        private static void CollectWallpaperChanges(ulong lot, List<SurfaceCell> changed)
        {
            var recipes = new Dictionary<string, FloorRecipe>();
            foreach (SurfaceCell before in sWallpaperEdits.Values)
            {
                var after = new SurfaceCell { Kind = SurfaceWallpaper };
                Array.Copy(before.Coords, after.Coords, before.Coords.Length);
                Array.Copy(before.Words, 16, after.Words, 16, 2);
                if (ReadWallpaper(lot, after, after.Words) != 1 ||
                    EqualSurfaceWords(before.Words, after.Words)) continue;
                if (HasFloorRecipe(after.Words))
                {
                    string key = FloorRecipeKey(after.Words, FloorPresetOffset);
                    FloorRecipe recipe;
                    if (!recipes.TryGetValue(key, out recipe))
                    {
                        // A later repaint can release the original preset before
                        // the existing upload queue reaches this committed face.
                        recipe = ReadFloorRecipe(lot, after.Words);
                        recipes.Add(key, recipe);
                    }
                    after.CapturedRecipe = recipe;
                }
                changed.Add(after);
            }
            sWallpaperEdits.Clear();
        }

        private static void QueueConfirmedWallpaper(ulong lot)
        {
            ReadWallpaperEdits();
            if (sWallpaperEdits.Count == 0) return;
            var changed = new List<SurfaceCell>(sWallpaperEdits.Count);
            CollectWallpaperChanges(lot, changed);
            if (changed.Count == 0) return;
            sSurfaceBatches.Enqueue(new SurfaceBatch { Lot = lot, Cells = changed });
            Log("construction confirmed wallpaper lot=" + lot + " faces=" + changed.Count);
        }
    }
}
#endif
