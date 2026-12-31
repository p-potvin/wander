using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Wander.Core.Share
{
    /// <summary>
    /// A file name from another device, made safe for this one: no folders, nothing Windows refuses or treats specially,
    /// nothing that makes the name read differently from what it is. The rules are Windows' on every system.
    /// </summary>
    public static class SafeName
    {
        private const int MaxLength = 180;
        private const string Forbidden = "<>:\"/\\|?*";

        private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
            "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
            "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
        };

        public static string Clean(string? name)
        {
            var last = (name ?? string.Empty).Split('/', '\\').Last();
            var kept = new StringBuilder(last.Length);
            foreach (var rune in last.EnumerateRunes())
            {
                // Format covers the marks that reverse the direction of text ("gpj.exe" shown as "exe.jpg")
                var category = Rune.GetUnicodeCategory(rune);
                if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                    or UnicodeCategory.ParagraphSeparator || rune == Rune.ReplacementChar) continue;
                if (rune.IsBmp && Forbidden.Contains((char)rune.Value)) kept.Append('_');
                else kept.Append(rune.ToString());
            }

            var clean = kept.ToString().Trim().TrimEnd('.', ' ');
            if (clean.Length == 0) return "file";

            if (clean.Length > MaxLength)
            {
                var ext = Path.GetExtension(clean);
                if (ext.Length > 20) ext = string.Empty;
                var cut = MaxLength - ext.Length;
                if (char.IsHighSurrogate(clean[cut - 1])) cut--;
                clean = clean[..cut].TrimEnd('.', ' ') + ext;
            }

            // "NUL.txt" is the device NUL too; desktop.ini changes how its folder is shown
            var stem = clean.Split('.')[0].TrimEnd();
            if (Reserved.Contains(stem) || clean.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) clean = "_" + clean;
            return clean;
        }

        /// <summary>Moves a finished file into a folder under its name, or "Name (2)" and so on: nothing is overwritten.</summary>
        public static string MoveInto(string file, string folder, string name)
        {
            var stem = Path.GetFileNameWithoutExtension(name);
            var ext = Path.GetExtension(name);
            if (stem.Length == 0) (stem, ext) = (name, string.Empty);   // ".gitignore"
            for (var n = 1; ; n++)
            {
                var target = Path.Combine(folder, n == 1 ? name : $"{stem} ({n}){ext}");
                if (File.Exists(target) || Directory.Exists(target)) continue;
                try
                {
                    File.Move(file, target, overwrite: false);
                    return target;
                }
                catch (IOException) when (File.Exists(target) && File.Exists(file))
                {
                    // another file took the name in between
                }
            }
        }
    }
}
