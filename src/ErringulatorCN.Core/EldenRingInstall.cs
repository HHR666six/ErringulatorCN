using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ErringulatorCN.Core
{
    public static class EldenRingInstall
    {
        /// <summary>常见安装位置（注册表探测失败时的后备）。</summary>
        private static readonly string[] DefaultGameDirs =
        {
            @"D:\steam\steamapps\common\ELDEN RING\Game",
            @"C:\Program Files (x86)\Steam\steamapps\common\ELDEN RING\Game",
            @"C:\Program Files\Steam\steamapps\common\ELDEN RING\Game",
            @"E:\steam\steamapps\common\ELDEN RING\Game",
            @"F:\steam\steamapps\common\ELDEN RING\Game",
        };

        /// <summary>通过注册表找 Steam，并解析 libraryfolders.vdf 里的所有库目录。</summary>
        public static string FindGameDir()
        {
            var candidates = new List<string>();
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    using RegistryKey key =
                        Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam") ??
                        Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Valve\Steam");

                    string steamPath = key?.GetValue("InstallPath") as string;
                    if (!string.IsNullOrWhiteSpace(steamPath) && Directory.Exists(steamPath))
                    {
                        candidates.Add(Path.Combine(steamPath, "steamapps", "common", "ELDEN RING", "Game"));

                        string vdf = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
                        if (File.Exists(vdf))
                        {
                            foreach (string line in File.ReadLines(vdf))
                            {
                                Match m = Regex.Match(line, "\"path\"\\s+\"(.+?)\"");
                                if (!m.Success) continue;
                                string lib = m.Groups[1].Value.Replace("\\\\", "\\");
                                candidates.Add(Path.Combine(lib, "steamapps", "common", "ELDEN RING", "Game"));
                            }
                        }
                    }
                }
            }
            catch { /* 注册表不可用时退回常见路径 */ }

            candidates.AddRange(DefaultGameDirs);

            foreach (string dir in candidates)
            {
                try
                {
                    if (File.Exists(Path.Combine(dir, "regulation.bin")))
                        return dir;
                }
                catch { }
            }
            return null;
        }
    }
}
