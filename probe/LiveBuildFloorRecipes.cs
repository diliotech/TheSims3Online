#if NATIVE_BUILD_TRACE
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const uint FloorRecipeOpen = 19, FloorRecipeRead = 20,
            FloorRecipeBegin = 21, FloorRecipeWrite = 22, FloorRecipeCommit = 23;
        private const uint FloorPresetType = 0x044ae110;
        private const int MaxFloorRecipes = 16, MaxFloorRecipeLength = 32768;
        private const int FloorPresetOffset = 12;

        private sealed class FloorRecipe
        {
            internal readonly uint[] Key = new uint[4];
            internal string Xml;
        }

        private static bool HasFloorRecipe(uint[] words)
        {
            return words[FloorPresetOffset + 2] == FloorPresetType &&
                (words[FloorPresetOffset] | words[FloorPresetOffset + 1]) != 0;
        }

        private static string FloorRecipeKey(uint[] words, int offset)
        {
            return words[offset].ToString("x8") + words[offset + 1].ToString("x8") +
                words[offset + 2].ToString("x8") + words[offset + 3].ToString("x8");
        }

        private static void NormalizeFloorRecipe(uint[] words)
        {
            if (HasFloorRecipe(words)) Array.Clear(words, 4, 8);
        }

        private static FloorRecipe ReadFloorRecipe(ulong lot, uint[] descriptor)
        {
            var recipe = new FloorRecipe();
            Array.Copy(descriptor, FloorPresetOffset, recipe.Key, 0, 4);
            int length = SurfaceRequest(FloorRecipeOpen, ref lot, SurfaceFloor, null, recipe.Key);
            if (length <= 0 || length > MaxFloorRecipeLength) return null;
            var text = new StringBuilder(length);
            var coords = new byte[4];
            var words = new uint[600];
            for (int offset = 0; offset < length;)
            {
                WriteSurfaceShort(coords, 0, offset);
                int count = SurfaceRequest(FloorRecipeRead, ref lot, SurfaceFloor, coords, words);
                if (count <= 0 || count > 1200 || count > length - offset) return null;
                for (int i = 0; i < count; i++)
                    text.Append((char)(words[i / 2] >> ((i % 2) * 16)));
                offset += count;
            }
            recipe.Xml = text.ToString();
            return IsFloorRecipeXml(recipe.Xml) ? recipe : null;
        }

        private static bool IsFloorRecipeXml(string text)
        {
            return !String.IsNullOrEmpty(text) && text.Length <= MaxFloorRecipeLength &&
                text.TrimStart().StartsWith("<", StringComparison.Ordinal) &&
                text.IndexOf("<!", StringComparison.Ordinal) < 0 && text.IndexOf('\0') < 0;
        }

        private static bool RegisterFloorRecipe(ulong lot, FloorRecipe recipe)
        {
            var words = new uint[600];
            Array.Copy(recipe.Key, words, 4);
            words[4] = (uint)recipe.Xml.Length;
            if (SurfaceRequest(FloorRecipeBegin, ref lot, SurfaceFloor, null, words) != 1) return false;
            for (int offset = 0; offset < recipe.Xml.Length;)
            {
                int count = Math.Min(1196, recipe.Xml.Length - offset);
                words[0] = (uint)offset;
                words[1] = (uint)count;
                Array.Clear(words, 2, (count + 1) / 2);
                for (int i = 0; i < count; i++)
                    words[2 + i / 2] |= (uint)recipe.Xml[offset + i] << ((i % 2) * 16);
                if (SurfaceRequest(FloorRecipeWrite, ref lot, SurfaceFloor, null, words) != 1) return false;
                offset += count;
            }
            return SurfaceRequest(FloorRecipeCommit, ref lot, SurfaceFloor, null, null) == 1;
        }

        private static void AppendFloorRecipes(WireWriter writer, Dictionary<string, FloorRecipe> recipes)
        {
            int count = 0;
            foreach (FloorRecipe recipe in recipes.Values) if (recipe != null) count++;
            writer.Token(count.ToString(CultureInfo.InvariantCulture));
            foreach (FloorRecipe recipe in recipes.Values)
            {
                if (recipe == null) continue;
                foreach (uint word in recipe.Key) writer.Token(word.ToString(CultureInfo.InvariantCulture));
                writer.Token(recipe.Xml);
            }
        }

        private static bool ReadFloorRecipes(WireReader reader, ulong lot)
        {
            int count = Int32.Parse(reader.Token(), CultureInfo.InvariantCulture);
            if (count < 0 || count > MaxFloorRecipes) throw new InvalidOperationException("construction floor recipe count");
            var recipes = new List<FloorRecipe>(count);
            for (int i = 0; i < count; i++)
            {
                var recipe = new FloorRecipe();
                for (int word = 0; word < 4; word++) recipe.Key[word] = UInt32.Parse(reader.Token(), CultureInfo.InvariantCulture);
                recipe.Xml = reader.Token();
                if (recipe.Key[2] != FloorPresetType || !IsFloorRecipeXml(recipe.Xml))
                    throw new InvalidOperationException("construction floor recipe format");
                recipes.Add(recipe);
            }
            reader.End();
            foreach (FloorRecipe recipe in recipes)
                if (!RegisterFloorRecipe(lot, recipe))
                    throw new InvalidOperationException("construction floor recipe registration key=" + FloorRecipeKey(recipe.Key, 0));
            if (count > 0) Log("construction floor material recipes registered=" + count + " lot=" + lot);
            return count > 0;
        }
    }
}
#endif
