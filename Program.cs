using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

[assembly: AssemblyTitle("DirScan - 大文件 / 旧文件扫描器")]
[assembly: AssemblyProduct("DirScan")]
[assembly: AssemblyVersion("1.1.0.0")]

namespace DirScan
{
    class Options
    {
        public string Directory = ".";
        public int Top = 20;
        public long MinSize = 0;
        public int OlderThanDays = -1;   // -1 表示不过滤
        public string Sort = "size";     // size | time
        public string NamePattern = null;
        public int MaxDepth = -1;                // -1 表示不限深度
        public List<string> ExcludePatterns = new List<string>();
        public bool ShowSummary = false;
        public string CsvPath = null;
        public bool ShowHelp = false;
    }

    class FileEntry
    {
        public long Size;
        public DateTime LastWrite;
        public string FullPath;
    }

    class DirNode
    {
        public string Path;
        public int Depth;
    }

    class TypeStat
    {
        public string Extension;
        public long Count;
        public long TotalBytes;
    }

    class ScanStats
    {
        public long TotalFiles;
        public long TotalBytes;
        public int SkippedDirs;
        public int SkippedFiles;
    }

    class Program
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        static int Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; }
            catch { /* 某些重定向环境下可能失败，忽略 */ }

            Options options;
            string error;
            if (!TryParseArgs(args, out options, out error))
            {
                Console.Error.WriteLine("错误: " + error);
                Console.Error.WriteLine("使用 --help 查看帮助。");
                return 1;
            }

            if (options.ShowHelp)
            {
                PrintUsage();
                return 0;
            }

            return Run(options);
        }

        // ---------------- 参数解析 ----------------

        static bool TryParseArgs(string[] args, out Options options, out string error)
        {
            options = new Options();
            error = null;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];

                if (arg == "-h" || arg == "--help")
                {
                    options.ShowHelp = true;
                    return true;
                }

                string name = arg;
                string inlineValue = null;
                if (arg.StartsWith("--", StringComparison.Ordinal))
                {
                    int eq = arg.IndexOf('=');
                    if (eq >= 0)
                    {
                        name = arg.Substring(0, eq);
                        inlineValue = arg.Substring(eq + 1);
                    }
                }

                if (name == "-t" || name == "--top")
                {
                    string value = GetValue(args, ref i, inlineValue, out error);
                    if (error != null) return false;
                    int n;
                    if (!int.TryParse(value, out n) || n < 1)
                    {
                        error = "--top 需要大于等于 1 的整数，收到: " + value;
                        return false;
                    }
                    options.Top = n;
                }
                else if (name == "-m" || name == "--min-size")
                {
                    string value = GetValue(args, ref i, inlineValue, out error);
                    if (error != null) return false;
                    long bytes;
                    if (!TryParseSize(value, out bytes))
                    {
                        error = "无法识别的大小: " + value + "（示例: 500KB、100MB、2GB）";
                        return false;
                    }
                    options.MinSize = bytes;
                }
                else if (name == "-o" || name == "--older-than")
                {
                    string value = GetValue(args, ref i, inlineValue, out error);
                    if (error != null) return false;
                    int n;
                    if (!int.TryParse(value, out n) || n < 0)
                    {
                        error = "--older-than 需要大于等于 0 的整数，收到: " + value;
                        return false;
                    }
                    options.OlderThanDays = n;
                }
                else if (name == "-s" || name == "--sort")
                {
                    string value = GetValue(args, ref i, inlineValue, out error);
                    if (error != null) return false;
                    string v = value.Trim().ToLowerInvariant();
                    if (v != "size" && v != "time")
                    {
                        error = "--sort 只支持 size 或 time，收到: " + value;
                        return false;
                    }
                    options.Sort = v;
                }
                else if (name == "--name")
                {
                    string value = GetValue(args, ref i, inlineValue, out error);
                    if (error != null) return false;
                    if (value.Trim().Length == 0)
                    {
                        error = "--name 需要一个通配符，如 *.log";
                        return false;
                    }
                    options.NamePattern = value.Trim();
                }
                else if (name == "-d" || name == "--depth")
                {
                    string value = GetValue(args, ref i, inlineValue, out error);
                    if (error != null) return false;
                    int n;
                    if (!int.TryParse(value, out n) || n < 0)
                    {
                        error = "--depth 需要大于等于 0 的整数，收到: " + value;
                        return false;
                    }
                    options.MaxDepth = n;
                }
                else if (name == "-x" || name == "--exclude")
                {
                    string value = GetValue(args, ref i, inlineValue, out error);
                    if (error != null) return false;
                    if (value.Trim().Length == 0)
                    {
                        error = "--exclude 需要一个目录名或通配符，如 node_modules";
                        return false;
                    }
                    options.ExcludePatterns.Add(value.Trim());
                }
                else if (name == "--summary")
                {
                    options.ShowSummary = true;
                }
                else if (name == "--csv")
                {
                    string value = GetValue(args, ref i, inlineValue, out error);
                    if (error != null) return false;
                    if (value.Trim().Length == 0)
                    {
                        error = "--csv 需要一个输出文件路径";
                        return false;
                    }
                    options.CsvPath = value.Trim();
                }
                else if (arg.StartsWith("-", StringComparison.Ordinal))
                {
                    error = "未知选项: " + arg;
                    return false;
                }
                else
                {
                    if (options.Directory != ".")
                    {
                        error = "只能指定一个目录，之前已给定: " + options.Directory;
                        return false;
                    }
                    options.Directory = arg;
                }
            }

            return true;
        }

        static string GetValue(string[] args, ref int index, string inlineValue, out string error)
        {
            error = null;
            if (inlineValue != null) return inlineValue;
            if (index + 1 >= args.Length)
            {
                error = "选项缺少参数值";
                return null;
            }
            index++;
            return args[index];
        }

        static bool TryParseSize(string text, out long bytes)
        {
            bytes = 0;
            Match m = Regex.Match(text,
                @"^\s*(\d+(?:\.\d+)?)\s*(B|KB|MB|GB|TB)?\s*$",
                RegexOptions.IgnoreCase);
            if (!m.Success) return false;

            double number;
            if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, Inv, out number))
                return false;

            string unit = m.Groups[2].Value.ToUpperInvariant();
            double factor;
            switch (unit)
            {
                case "":  factor = 1; break;
                case "B": factor = 1; break;
                case "KB": factor = 1024.0; break;
                case "MB": factor = 1024.0 * 1024; break;
                case "GB": factor = 1024.0 * 1024 * 1024; break;
                case "TB": factor = 1024.0 * 1024 * 1024 * 1024; break;
                default: return false;
            }

            double result = number * factor;
            if (result < 0 || result > long.MaxValue) return false;
            bytes = (long)result;
            return true;
        }

        // ---------------- 扫描 ----------------

        static IEnumerable<FileEntry> SafeEnumerateFiles(string root, int maxDepth,
                                                          List<string> excludePatterns, ScanStats stats)
        {
            Queue<DirNode> dirs = new Queue<DirNode>();
            dirs.Enqueue(new DirNode { Path = root, Depth = 0 });

            while (dirs.Count > 0)
            {
                DirNode node = dirs.Dequeue();
                string dir = node.Path;

                // 命中排除规则：整个目录不再进入（也不会计入跳过数，属于主动排除）
                if (IsExcludedDir(dir, root, excludePatterns))
                    continue;

                string[] files;
                try
                {
                    files = Directory.GetFiles(dir);
                }
                catch (Exception)
                {
                    stats.SkippedDirs++;
                    continue; // 无权限或其他 IO 问题，跳过整个目录
                }

                foreach (string file in files)
                {
                    FileInfo info;
                    try
                    {
                        info = new FileInfo(file);
                    }
                    catch (Exception)
                    {
                        stats.SkippedFiles++;
                        continue;
                    }

                    stats.TotalFiles++;
                    stats.TotalBytes += info.Length;

                    yield return new FileEntry
                    {
                        Size = info.Length,
                        LastWrite = info.LastWriteTime,
                        FullPath = file
                    };
                }

                // 深度限制：当前层已到最大深度，就不再往下一层走
                if (maxDepth >= 0 && node.Depth >= maxDepth)
                    continue;

                string[] subDirs;
                try
                {
                    subDirs = Directory.GetDirectories(dir);
                }
                catch (Exception)
                {
                    stats.SkippedDirs++;
                    continue;
                }

                foreach (string sub in subDirs)
                {
                    try
                    {
                        // 跳过符号链接 / junction，避免目录循环
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                            continue;
                        dirs.Enqueue(new DirNode { Path = sub, Depth = node.Depth + 1 });
                    }
                    catch (Exception)
                    {
                        stats.SkippedDirs++;
                    }
                }
            }
        }

        static bool IsExcludedDir(string dir, string root, List<string> patterns)
        {
            if (patterns == null || patterns.Count == 0)
                return false;

            string name = Path.GetFileName(dir);
            string relative = ToDisplayPath(dir, root);

            foreach (string pattern in patterns)
            {
                if (WildcardMatch(pattern, name) ||
                    WildcardMatch(pattern, relative) ||
                    WildcardMatch(pattern, dir))
                    return true;
            }
            return false;
        }

        // ---------------- 主流程 ----------------

        static int Run(Options options)
        {
            string root;
            try
            {
                root = Path.GetFullPath(options.Directory);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("错误: 无法解析目录路径 " + options.Directory + "（" + ex.Message + "）");
                return 1;
            }

            if (!Directory.Exists(root))
            {
                Console.Error.WriteLine("错误: 目录不存在: " + root);
                return 1;
            }

            DateTime now = DateTime.Now;
            DateTime olderCutoff = now.AddDays(-options.OlderThanDays); // 仅当启用时使用
            bool filterByTime = options.OlderThanDays >= 0;

            Console.WriteLine("扫描目录: " + root);
            List<string> rules = new List<string>();
            if (options.MinSize > 0)
                rules.Add("大小 >= " + HumanSize(options.MinSize));
            if (filterByTime)
                rules.Add("修改时间早于 " + options.OlderThanDays + " 天前（" + olderCutoff.ToString("yyyy-MM-dd") + "）");
            if (options.NamePattern != null)
                rules.Add("文件名匹配 " + options.NamePattern);
            if (options.MaxDepth >= 0)
                rules.Add("最大深度 " + options.MaxDepth);
            if (options.ExcludePatterns.Count > 0)
                rules.Add("排除目录: " + string.Join(", ", options.ExcludePatterns.ToArray()));
            Console.WriteLine("过滤条件: " + (rules.Count == 0 ? "无" : string.Join("; ", rules)));
            Console.WriteLine("排序: " + (options.Sort == "size" ? "从大到小" : "从旧到新") +
                              "，显示前 " + options.Top + " 条");
            Console.WriteLine();

            ScanStats stats = new ScanStats();
            List<FileEntry> matched = new List<FileEntry>();
            long matchedBytes = 0;

            foreach (FileEntry entry in SafeEnumerateFiles(root, options.MaxDepth,
                                                            options.ExcludePatterns, stats))
            {
                if (options.MinSize > 0 && entry.Size < options.MinSize) continue;
                if (filterByTime && entry.LastWrite >= olderCutoff) continue;
                if (options.NamePattern != null &&
                    !WildcardMatch(options.NamePattern, Path.GetFileName(entry.FullPath)))
                    continue;

                matched.Add(entry);
                matchedBytes += entry.Size;
            }

            if (options.Sort == "size")
                matched.Sort((a, b) => b.Size.CompareTo(a.Size));
            else
                matched.Sort((a, b) => a.LastWrite.CompareTo(b.LastWrite));

            if (options.CsvPath != null)
            {
                if (!ExportCsv(options.CsvPath, matched))
                {
                    Console.Error.WriteLine("错误: CSV 导出失败，路径不可写: " + options.CsvPath);
                    return 1;
                }
                Console.WriteLine("CSV 已导出: " + Path.GetFullPath(options.CsvPath));
            }

            Console.WriteLine("  " + "大小".PadLeft(10) + "  " + "修改时间".PadRight(16) + "  路径");
            Console.WriteLine("  " + new string('-', 10) + "  " + new string('-', 16) + "  " + new string('-', 40));

            int shown = 0;
            foreach (FileEntry entry in matched)
            {
                if (shown >= options.Top) break;
                Console.WriteLine("  " + HumanSize(entry.Size).PadLeft(10) + "  " +
                                  entry.LastWrite.ToString("yyyy-MM-dd HH:mm", Inv).PadRight(16) + "  " +
                                  ToDisplayPath(entry.FullPath, root));
                shown++;
            }

            if (shown == 0)
            {
                Console.WriteLine("  （没有符合条件的文件）");
            }

            if (options.ShowSummary)
            {
                Console.WriteLine();
                PrintTypeSummary(matched, matchedBytes);
            }

            Console.WriteLine();
            Console.WriteLine("共扫描 " + stats.TotalFiles.ToString("N0", Inv) + " 个文件 / " +
                              HumanSize(stats.TotalBytes) +
                              "；命中 " + matched.Count.ToString("N0", Inv) + " 个 / " +
                              HumanSize(matchedBytes) +
                              "，显示 " + shown + " 条。");
            if (stats.SkippedDirs > 0 || stats.SkippedFiles > 0)
            {
                Console.WriteLine("（跳过 " + stats.SkippedDirs + " 个不可访问目录、" +
                                  stats.SkippedFiles + " 个不可访问文件）");
            }

            return 0;
        }

        static void PrintTypeSummary(List<FileEntry> entries, long totalBytes)
        {
            Dictionary<string, TypeStat> map =
                new Dictionary<string, TypeStat>(StringComparer.OrdinalIgnoreCase);

            foreach (FileEntry entry in entries)
            {
                string ext;
                try
                {
                    ext = Path.GetExtension(entry.FullPath);
                }
                catch (Exception)
                {
                    ext = "";
                }
                if (ext.Length == 0)
                    ext = "(无扩展名)";

                TypeStat stat;
                if (!map.TryGetValue(ext, out stat))
                {
                    stat = new TypeStat { Extension = ext };
                    map[ext] = stat;
                }
                stat.Count++;
                stat.TotalBytes += entry.Size;
            }

            Console.WriteLine("===== 文件类型统计（按总大小排序） =====");
            if (map.Count == 0)
            {
                Console.WriteLine("  （没有数据）");
                return;
            }

            Console.WriteLine("  " + "扩展名".PadRight(12) + " " + "文件数".PadLeft(6) +
                              "  " + "总大小".PadLeft(10) + "  " + "占比".PadLeft(6));
            Console.WriteLine("  " + new string('-', 44));

            List<TypeStat> list = new List<TypeStat>(map.Values);
            list.Sort(delegate(TypeStat a, TypeStat b)
            {
                int c = b.TotalBytes.CompareTo(a.TotalBytes);
                if (c != 0) return c;
                c = b.Count.CompareTo(a.Count);
                if (c != 0) return c;
                return string.Compare(a.Extension, b.Extension, StringComparison.OrdinalIgnoreCase);
            });

            foreach (TypeStat stat in list)
            {
                double percent = totalBytes > 0 ? stat.TotalBytes * 100.0 / totalBytes : 0.0;
                Console.WriteLine("  " + stat.Extension.PadRight(12) + " " +
                                  stat.Count.ToString("N0", Inv).PadLeft(6) + "  " +
                                  HumanSize(stat.TotalBytes).PadLeft(10) + "  " +
                                  percent.ToString("0.0", Inv).PadLeft(5) + "%");
            }
        }

        static bool ExportCsv(string path, List<FileEntry> entries)
        {
            try
            {
                List<string> lines = new List<string>();
                lines.Add("SizeBytes,SizeHuman,LastWriteTime,FullPath");
                foreach (FileEntry entry in entries)
                {
                    lines.Add(string.Join(",",
                        entry.Size.ToString(Inv),
                        CsvQuote(HumanSize(entry.Size)),
                        CsvQuote(entry.LastWrite.ToString("yyyy-MM-dd HH:mm:ss", Inv)),
                        CsvQuote(entry.FullPath)));
                }
                File.WriteAllLines(path, lines.ToArray(), new UTF8Encoding(true)); // UTF-8 BOM，Excel 打开不乱码
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        static string CsvQuote(string value)
        {
            if (value.IndexOfAny(new char[] { ',', '"', '\r', '\n' }) >= 0)
                return "\"" + value.Replace("\"", "\"\"") + "\"";
            return value;
        }

        // ---------------- 工具函数 ----------------

        static bool WildcardMatch(string pattern, string text)
        {
            string regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            try
            {
                return Regex.IsMatch(text, regex, RegexOptions.IgnoreCase);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        static string HumanSize(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double value = bytes;
            int unit = 0;
            while (value >= 1024.0 && unit < units.Length - 1)
            {
                value /= 1024.0;
                unit++;
            }

            if (unit == 0)
                return bytes.ToString(Inv) + " B";

            return value.ToString("0.00", Inv) + " " + units[unit];
        }

        static string ToDisplayPath(string fullPath, string root)
        {
            string rootWithSep = root;
            char sep = Path.DirectorySeparatorChar;
            if (!rootWithSep.EndsWith(sep.ToString()))
                rootWithSep += sep;

            if (fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                return fullPath.Substring(rootWithSep.Length);

            return fullPath;
        }

        static void PrintUsage()
        {
            Console.WriteLine("DirScan 1.1 — 大文件 / 旧文件扫描器（只读扫描，不会修改或删除任何文件）");
            Console.WriteLine();
            Console.WriteLine("用法:");
            Console.WriteLine("  dirscan [目录] [选项]");
            Console.WriteLine();
            Console.WriteLine("  目录                     要扫描的目录，默认为当前目录");
            Console.WriteLine();
            Console.WriteLine("选项:");
            Console.WriteLine("  -t, --top N              只显示前 N 条结果（默认 20）");
            Console.WriteLine("  -m, --min-size SIZE      只显示不小于 SIZE 的文件，如 500KB、100MB、2GB");
            Console.WriteLine("  -o, --older-than N       只显示修改时间早于 N 天的文件，如 30");
            Console.WriteLine("  -s, --sort size|time     size=从大到小（默认），time=从旧到新");
            Console.WriteLine("      --name PATTERN       文件名通配符，如 *.log、backup_?.zip");
            Console.WriteLine("  -d, --depth N            只扫描到第 N 层子目录（0=只扫根目录里的文件）");
            Console.WriteLine("  -x, --exclude PATTERN    排除匹配的目录（可多次使用），如 node_modules、*\\temp");
            Console.WriteLine("      --summary            在结果后按文件扩展名统计文件数和总大小");
            Console.WriteLine("      --csv FILE           把命中结果同时导出为 CSV（带 BOM，Excel 可直接打开）");
            Console.WriteLine("  -h, --help               显示本帮助");
            Console.WriteLine();
            Console.WriteLine("示例:");
            Console.WriteLine("  dirscan C:\\Users\\me -m 100MB -t 10");
            Console.WriteLine("  dirscan D:\\data -o 90 -s time");
            Console.WriteLine("  dirscan D:\\data -m 100MB --exclude node_modules --exclude *\\temp -d 3");
            Console.WriteLine("  dirscan D:\\data --summary --csv result.csv");
            Console.WriteLine();
            Console.WriteLine("说明: 扫描器会跳过无权限访问的目录和符号链接，避免卡死或循环。");
        }
    }
}
