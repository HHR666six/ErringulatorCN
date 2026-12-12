using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using SoulsFormats;

namespace ErringulatorCN.Core
{
    internal sealed class DialogueSubtitles
    {
        // Keep the Oodle module loaded for the lifetime of its P/Invoke bindings.
        private static readonly Lazy<IntPtr> SteamOodle = new(() =>
        {
            string gameDir = EldenRingInstall.FindGameDir();
            return gameDir != null && NativeLibrary.TryLoad(
                Path.Combine(gameDir, "oo2core_6_win64.dll"), out IntPtr handle)
                ? handle : IntPtr.Zero;
        });

        private readonly Dictionary<int, int> _standard = new();
        private readonly Dictionary<int, int> _female = new();

        public static string FindSimplifiedChineseBundle(string inputDir)
        {
            string directory = Path.Combine(inputDir, "msg", "zhocn");
            foreach (string name in new[] { "menu_dlc02", "menu_dlc01", "menu" })
            {
                string path = Path.Combine(directory, name + ".msgbnd.dcx");
                if (File.Exists(path)) return path;
            }
            return null;
        }

        public static DialogueSubtitles Load(string path)
        {
            BND4 binder;
            try
            {
                binder = BND4.Read(path);
            }
            catch (DllNotFoundException) when (SteamOodle.Value != IntPtr.Zero)
            {
                binder = BND4.Read(path);
            }

            var subtitles = new DialogueSubtitles();
            // Apply base, DLC1, and DLC2 overrides independently for both text variants.
            foreach (BinderFile file in binder.Files.OrderBy(f => f.ID))
            {
                Dictionary<int, int> entries = file.ID switch
                {
                    1 or 360 or 460 => subtitles._standard,
                    4 or 363 or 463 => subtitles._female,
                    _ => null,
                };
                if (entries == null) continue;
                foreach (FMG.Entry entry in FMG.Read(file.Bytes).Entries)
                {
                    if (entry.Text != null) entries[entry.ID] = GetLengthBand(entry.Text);
                }
            }

            if (!subtitles._standard.Values.Any(band => band > 0))
                throw new InvalidDataException("字幕包里找不到可用的 TalkMsg 字幕。");
            return subtitles;
        }

        public int GetLengthBand(int id, bool female = false)
        {
            // A missing alternate falls back to standard text. An explicit blank
            // or malformed alternate makes the line unsuitable for swapping.
            if (female && _female.TryGetValue(id, out int alternate))
                return alternate;
            return _standard.GetValueOrDefault(id);
        }

        private static int GetLengthBand(string text)
        {
            int length = 0;
            foreach (Rune rune in text.EnumerateRunes())
            {
                if (rune.Value is '<' or '>' or 0xFFFD ||
                    Rune.GetUnicodeCategory(rune) is UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned ||
                    (Rune.IsControl(rune) && !Rune.IsWhiteSpace(rune)))
                    return 0;
                if (Rune.IsLetterOrDigit(rune)) length++;
            }

            // Text length is only a proxy for spoken duration. Keep the smallest
            // bands for short utterances where a swap would be most noticeable.
            return length switch
            {
                0 => 0,
                <= 8 => 1 + (length - 1) / 2,
                <= 20 => 5 + (length - 9) / 4,
                _ => 8 + (length - 21) / 8,
            };
        }
    }
}
