#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX || (!UNITY_EDITOR && (UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX))
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine;

namespace PCRCaculator.Guild
{
    internal static class GuildAxisImage
    {
        internal static Task<string> RecognizeFileAsync(string path, CancellationToken token)
        {
            var file = new FileInfo(path);
            string extension = file.Extension.ToLowerInvariant();
            if (extension != ".png" && extension != ".jpg" && extension != ".jpeg") throw new FormatException("请选择 PNG 或 JPEG 图片。");
            if (!file.Exists) throw new FileNotFoundException("找不到所选图片。", file.FullName);
            if (file.Length > 32 * 1024 * 1024) throw new InvalidDataException("图片超过 32 MB，请裁剪后重试。");
            string assets = Application.streamingAssetsPath;
            string python = Environment.GetEnvironmentVariable("PCR_AXIS_PYTHON");
#if UNITY_EDITOR_OSX || (!UNITY_EDITOR && UNITY_STANDALONE_OSX)
            const bool nativeIsVision = true;
            string executable = "/usr/bin/osascript", args = "-l JavaScript GuildAxisVision.jxa";
#else
            const bool nativeIsVision = false;
            string executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
            string args = "-NoLogo -NoProfile -NonInteractive -STA -ExecutionPolicy Bypass -File GuildAxisOcr.ps1";
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(python))
            {
                python = Path.Combine(local, "PCRCalculator", "AxisOCR", "Scripts", "python.exe");
                var baseDir = Path.Combine(local, "Programs", "Python");
                if (!File.Exists(python) && Directory.Exists(baseDir))
                    foreach (var dir in Directory.EnumerateDirectories(baseDir, "Python3*"))
                        if (Directory.Exists(Path.Combine(dir, "Lib", "site-packages", "rapidocr_onnxruntime-1.4.4.dist-info")) && File.Exists(Path.Combine(dir, "python.exe"))) { python = Path.Combine(dir, "python.exe"); break; }
            }
#endif
            bool nativeLayout = !File.Exists(python);
            if (!nativeLayout) { executable = Path.GetFullPath(python); args = "-I -B -X utf8 GuildAxisRead.py"; }
            var options = new ProcessStartInfo(executable, args) {
                WorkingDirectory = assets, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            options.EnvironmentVariables["GUILD_AXIS_IMAGE"] = file.FullName;
            return Task.Run(async () =>
            {
                using (var process = Process.Start(options))
                {
                    var text = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
                    try
                    {
                        var elapsed = Stopwatch.StartNew();
                        while (!process.WaitForExit(150))
                        {
                            token.ThrowIfCancellationRequested();
                            if (elapsed.Elapsed.TotalSeconds > 90) throw new TimeoutException("识别超时，可裁剪图片或粘贴文字。");
                        }
                        token.ThrowIfCancellationRequested();
                        var message = (await error).Trim(); var result = (await text).Trim();
                        bool usingVision = nativeLayout && nativeIsVision;
                        if (process.ExitCode != 0 || (!usingVision && message.Length != 0)) throw new InvalidDataException("图片识别失败：" + message);
                        if (result.Length == 0) throw new InvalidDataException("图片中未识别到文字。");
                        return nativeLayout ? FormatTable(result) : result;
                    }
                    finally { if (!process.HasExited) { process.Kill(); process.WaitForExit(); } }
                }
            }, token);
        }

        // WinRT and Vision return words in top-down image coordinates, independent of OCR engine reading order.
        private sealed class Word
        {
            public string Text { get; set; }
            public double X { get; set; }
            public double Right { get; set; }
            public double Y { get; set; }
            public double H { get; set; }
            public bool Uncertain { get; set; }
        }

        private sealed class Row
        {
            public List<Word> Words = new List<Word>();
            public double Y, H;
            public string Text;
        }

        private static string FormatTable(string json)
        {
            var rows = new List<Row>();
            foreach (var word in JsonConvert.DeserializeObject<Word[]>(json).OrderBy(w => w.Y).ThenBy(w => w.X))
            {
                Row target = null; double best = double.MaxValue;
                for (int i = rows.Count - 1; i >= 0; i--)
                {
                    var row = rows[i]; double d = Math.Abs(row.Y - word.Y);
                    if (d > Math.Max(row.H, word.H) * 2 && i < rows.Count - 3) break;
                    if (d <= Math.Min(row.H, word.H) * .55 && d < best) { target = row; best = d; }
                }
                if (target == null) { target = new Row(); rows.Add(target); }
                int n = target.Words.Count;
                target.Y = (n * target.Y + word.Y) / (n + 1); target.H = (n * target.H + word.H) / (n + 1);
                target.Words.Add(word);
            }
            rows = rows.OrderBy(r => r.Y).ToList();
            foreach (var row in rows)
            {
                var line = new StringBuilder(); Word prev = null;
                row.Words = row.Words.OrderBy(w => w.X).ToList();
                foreach (var w in row.Words)
                {
                    if (prev != null)
                    {
                        double gap = w.X - prev.Right, h = Math.Min(w.H, prev.H);
                        if (gap > h * .85) line.Append('\t');
                        else if (gap > h * .20 && Regex.IsMatch(prev.Text, "[a-zA-Z0-9]$") && Regex.IsMatch(w.Text, "^[a-zA-Z0-9]")) line.Append(' ');
                    }
                    line.Append(w.Text); prev = w;
                }
                row.Text = line.ToString();
            }
            if (!rows.Any(r => Regex.IsMatch(r.Text, @"[\u3400-\u9fff]"))) throw new InvalidDataException("未读到中文，请提供清晰原图。");
            int header = rows.FindIndex(r => { string s = GuildAxisText.Key(r.Text); return Regex.IsMatch(s, "秒数|时间") && Regex.IsMatch(s, "角色|操作|说明"); });
            if (header >= 0)
            {
                var head = rows[header]; double colEnd = head.Words[0].Right + head.H * 1.4;
                bool mergedHeading = Regex.IsMatch(head.Words[0].Text, "角色|操作|说明");
                var ys = new List<double>(); int last = int.MaxValue;
                for (int i = header + 1; i < rows.Count; i++)
                {
                    var row = rows[i];
                    if (GuildAxisText.Key(row.Text) == "timeup") break;
                    string clock = GuildAxisText.Key(string.Concat(row.Words.Where(w => w.X < colEnd).Select(w => w.Text)));
                    bool hasAction = row.Words.Any(w => w.X >= colEnd);
                    if (mergedHeading || row.Words.Count == 1)
                    {
                        // An accurate Vision observation can cover the whole line. Trust an explicit clock
                        // and action boundary in its text, never invent a missing time or operation.
                        var inline = Regex.Match(row.Text.Trim().Normalize(NormalizationForm.FormKC),
                            @"^(开局|开场|[0-9]:[0-5][0-9]|[0-9]{1,3})(?:[\s|]+|(?=[\u3400-\u9fff]))(?=[^\s|])");
                        if (inline.Success) { clock = inline.Groups[1].Value; hasAction = true; }
                    }
                    if (Regex.IsMatch(clock, @"^(?:[0-9]{1,3}|[0-9]:[0-5][0-9])$"))
                    {
                        int value = int.Parse(clock.Replace(":", ""));
                        if (value > last) row.Text = "【请核对倒计时】" + row.Text;
                        last = value;
                    }
                    else if (clock != "开局" && clock != "开场") row.Text = "【请核对秒数或续行】" + row.Text;
                    if (!hasAction) row.Text = "【缺少操作】" + row.Text;
                    ys.Add(row.Y);
                }
                if (ys.Count == 0) throw new InvalidDataException("没有读到时间表。");
                if (ys.Count >= 4)
                {
                    var gaps = ys.Skip(1).Select((y,i) => y - ys[i]).ToArray();
                    double pitch = gaps.OrderBy(x => x).ElementAt(gaps.Length / 2);
                    for (int i = 0; i < gaps.Length; i++)
                        if (gaps[i] > pitch * 1.78) rows[header + i + 2].Text = "【请核对上一行是否漏识别】" + rows[header + i + 2].Text;
                }
            }
            string draft = string.Join("\n", rows.Select(r => (r.Words.Any(w => w.Uncertain) ? "【请核对】" : "") + r.Text));
            return header >= 0 ? draft : "【请核对】未识别完整表头。请对照原图核对行数与时间，或粘贴文字。\n" + draft;
        }
    }
}
#endif
