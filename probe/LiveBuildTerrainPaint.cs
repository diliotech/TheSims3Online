#if NATIVE_BUILD_TRACE
using System;
using System.Collections.Generic;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const int SurfacePaint = 4;
        private const uint PaintReadKey = 12, PaintReadLayer = 13, PaintWriteRun = 15, PaintReadRun = 16;
        private const int PaintRunLength = 60;

        private sealed class PaintLayer
        {
            internal readonly uint[] Key = new uint[4];
            internal byte[] Alpha;
        }

        private static Dictionary<string, PaintLayer> sPaintBaseline;
        private static int sPaintWidth, sPaintDepth;

        private static int ReadSurfaceShort(byte[] bytes, int offset)
        { return bytes[offset] | (bytes[offset + 1] << 8); }

        private static void WriteSurfaceShort(byte[] bytes, int offset, int value)
        {
            if (value < 0 || value > UInt16.MaxValue) throw new ArgumentException("construction paint coordinate");
            bytes[offset] = (byte)value;
            bytes[offset + 1] = (byte)(value >> 8);
        }

        private static string PaintKey(uint[] words)
        { return words[0].ToString("x8") + words[1].ToString("x8") + words[2].ToString("x8") + words[3].ToString("x8"); }

        private static void ResetPaintEditor()
        {
            sPaintBaseline = null;
            sPaintWidth = sPaintDepth = 0;
        }

        private static void BeginPaintEditor(ulong lot)
        {
            ResetPaintEditor();
            sPaintBaseline = ReadPaintLayers(lot);
            Log("construction terrain paint baseline lot=" + lot + " ready=" + (sPaintBaseline != null));
        }

        private static Dictionary<string, PaintLayer> ReadPaintLayers(ulong lot)
        {
            var dims = new uint[3];
            if (SurfaceRequest(SurfaceDimensions, ref lot, SurfacePaint, null, dims) != 1 ||
                dims[0] < 1 || dims[0] > 509 || dims[1] < 1 || dims[1] > 509 || dims[2] > 64) return null;
            if (sPaintWidth != 0 && (dims[0] != sPaintWidth || dims[1] != sPaintDepth)) return null;
            sPaintWidth = (int)dims[0];
            sPaintDepth = (int)dims[1];
            int size = sPaintWidth * sPaintDepth;
            var coords = new byte[4];
            var block = new uint[600];
            var layers = new Dictionary<string, PaintLayer>();
            for (int i = 0; i < (int)dims[2]; i++)
            {
                var layer = new PaintLayer();
                coords[0] = (byte)i;
                coords[1] = coords[2] = coords[3] = 0;
                if (SurfaceRequest(PaintReadKey, ref lot, SurfacePaint, coords, layer.Key) != 1) return null;
                if ((layer.Key[0] | layer.Key[1] | layer.Key[2] | layer.Key[3]) == 0) continue;
                layer.Alpha = new byte[size];
                for (int offset = 0; offset < size;)
                {
                    WriteSurfaceShort(coords, 0, offset & 0xffff);
                    WriteSurfaceShort(coords, 2, offset >> 16);
                    block[0] = (uint)i;
                    int count = SurfaceRequest(PaintReadLayer, ref lot, SurfacePaint, coords, block);
                    int pixels = Math.Min(2400, size - offset);
                    if (count != (pixels + 3) / 4) return null;
                    for (int j = 0; j < pixels; j++) layer.Alpha[offset + j] = (byte)(block[j / 4] >> ((j % 4) * 8));
                    offset += pixels;
                }
                layers.Add(PaintKey(layer.Key), layer);
            }
            return layers;
        }

        private static void CollectPaintChanges(ulong lot, List<SurfaceCell> changed)
        {
            if (sPaintBaseline == null) return;
            Dictionary<string, PaintLayer> after = ReadPaintLayers(lot);
            if (after == null) { Log("construction paint snapshot unavailable lot=" + lot); return; }
            foreach (KeyValuePair<string, PaintLayer> layer in sPaintBaseline)
                if (!after.ContainsKey(layer.Key)) ComparePaintLayer(layer.Value, null, changed);
            foreach (KeyValuePair<string, PaintLayer> layer in after)
            {
                PaintLayer before;
                sPaintBaseline.TryGetValue(layer.Key, out before);
                ComparePaintLayer(before, layer.Value, changed);
            }
            sPaintBaseline = after;
        }

        private static void ComparePaintLayer(PaintLayer from, PaintLayer to, List<SurfaceCell> changed)
        {
            uint[] key = to == null ? from.Key : to.Key;
            for (int z = 0; z < sPaintDepth; z++)
            for (int x = 0; x < sPaintWidth; x += PaintRunLength)
            {
                int offset = z * sPaintWidth + x;
                int count = Math.Min(PaintRunLength, sPaintWidth - x);
                bool differs = false;
                for (int i = 0; i < count && !differs; i++)
                    differs = (from == null ? 0 : from.Alpha[offset + i]) != (to == null ? 0 : to.Alpha[offset + i]);
                if (!differs) continue;
                var cell = new SurfaceCell { Kind = SurfacePaint };
                WriteSurfaceShort(cell.Coords, 0, x);
                WriteSurfaceShort(cell.Coords, 2, z);
                Array.Copy(key, cell.Words, 4);
                cell.Words[4] = (uint)count;
                if (to != null)
                    for (int i = 0; i < count; i++)
                        cell.Words[5 + i / 4] |= (uint)to.Alpha[offset + i] << ((i % 4) * 8);
                changed.Add(cell);
            }
        }

        private static void AcceptPaintRun(SurfaceCell cell)
        {
            if (sPaintBaseline == null) return;
            int x = ReadSurfaceShort(cell.Coords, 0), z = ReadSurfaceShort(cell.Coords, 2);
            int count = (int)cell.Words[4];
            if (x + count > sPaintWidth || z >= sPaintDepth) return;
            string key = PaintKey(cell.Words);
            PaintLayer layer;
            if (!sPaintBaseline.TryGetValue(key, out layer))
            {
                layer = new PaintLayer { Alpha = new byte[sPaintWidth * sPaintDepth] };
                Array.Copy(cell.Words, layer.Key, 4);
                sPaintBaseline.Add(key, layer);
            }
            for (int i = 0; i < count; i++)
                layer.Alpha[z * sPaintWidth + x + i] = (byte)(cell.Words[5 + i / 4] >> ((i % 4) * 8));
        }
    }
}
#endif
