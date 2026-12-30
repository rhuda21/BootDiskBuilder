// BootDisk Builder - multi-boot disc builder (C# 5 / .NET Framework 4, compile with csc.exe, no SDK needed)
// Detects Windows / WinPE / Linux ISOs, lets you pick editions and the boot base, builds the disc folder
// (DISM merge + split, GRUB menu, BCD) and calls the WSL ISO builder, then can burn the result.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using System.Web.Script.Serialization;

[assembly: System.Reflection.AssemblyVersion("1.1.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.1.0.0")]

namespace BootDiskBuilder
{
    // ------------------------------------------------------------------ model
    enum IsoKind { Windows, WinPE, Linux, Unknown }

    class Edition
    {
        public IsoInfo Iso;
        public int Index;
        public string Name;
        public long Size;          // uncompressed size reported by DISM
        public bool Selected;
        public string Arch = "";
    }

    class IsoInfo
    {
        public string Path;
        public string FileName { get { return System.IO.Path.GetFileName(Path); } }
        public long SizeBytes;
        public string Label = "";
        public IsoKind Kind = IsoKind.Unknown;
        public string Product = "";        // e.g. Windows 11
        public string Build = "";          // e.g. 10.0.22621
        public string InstallFile = "";    // install.wim | install.esd
        public long InstallBytes;
        public bool HasUefi;               // efi\microsoft\boot\bcd present
        public bool Supported = true;
        public string Note = "";
        public bool Include = true;        // Linux / WinPE
        public bool IsBootBase;
        public List<Edition> Editions = new List<Edition>();
        public string KernelFile = "vmlinuz";
        public string InitrdFile = "initrd";
        public string LinuxDir = "casper";    // casper (Ubuntu family) or live (Debian family)
        public string Layout = ""; // archiso, miso, or dracut
        public string BaseDir = "";
        public string KernelPath = "";
        public string InitrdPath = "";
        public string Slug = "";              // folder name when not placed at the disc root
        public bool AtRoot = true;
    }

    // ------------------------------------------------------------------ helpers
    static class Sys
    {
        public static int Run(string file, string args, Action<string> onLine, Encoding enc, Process[] holder)
        {
            ProcessStartInfo psi = new ProcessStartInfo(file, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            if (enc != null) { psi.StandardOutputEncoding = enc; psi.StandardErrorEncoding = enc; }
            using (Process p = new Process())
            {
                p.StartInfo = psi;
                DataReceivedEventHandler h = delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null && onLine != null)
                    {
                        string t = e.Data.Replace("\0", "").TrimEnd();
                        if (t.Length > 0) onLine(t);
                    }
                };
                p.OutputDataReceived += h;
                p.ErrorDataReceived += h;
                p.Start();
                if (holder != null) holder[0] = p;
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                p.WaitForExit();
                p.WaitForExit();
                if (holder != null) holder[0] = null;
                return p.ExitCode;
            }
        }

        public static string Capture(string file, string args, out int exit)
        {
            StringBuilder sb = new StringBuilder();
            object gate = new object();
            exit = Run(file, args, delegate(string l) { lock (gate) { sb.AppendLine(l); } }, null, null);
            return sb.ToString();
        }

        public static string PS(string script, out int exit)
        {
            string enc = Convert.ToBase64String(Encoding.Unicode.GetBytes("$ProgressPreference = 'SilentlyContinue'; " + script));
            return Capture("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -EncodedCommand " + enc, out exit);
        }

        public static string Q(string s) { return "\"" + s + "\""; }

        public static string FormatSize(long b)
        {
            double g = b / 1073741824.0;
            if (g >= 1) return g.ToString("0.0") + " GB";
            return (b / 1048576.0).ToString("0") + " MB";
        }

        public static string MountIso(string iso)
        {
            for (int i = 0; i < 8; i++)
            {
                int ex;
                string o = PS("$i = Mount-DiskImage -ImagePath '" + iso.Replace("'", "''") + "' -PassThru; " +
                              "Start-Sleep -Milliseconds 400; " +
                              "$v = $i | Get-Volume; if ($v) { $v.DriveLetter }", out ex).Trim();
                string[] ls = o.Replace("\r", "").Split(new char[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
                string last = ls.Length > 0 ? ls[ls.Length - 1].Trim() : "";
                if (last.Length == 1 && char.IsLetter(last[0])) return last.ToUpper() + ":";
                Thread.Sleep(700);
            }
            return null;
        }

        public static void DismountIso(string iso)
        {
            int ex;
            PS("Dismount-DiskImage -ImagePath '" + iso.Replace("'", "''") + "' | Out-Null", out ex);
        }

        public static string ToWsl(string winPath)
        {
            int ex;
            string o = Capture("wsl.exe", "wslpath -a " + Q(winPath.Replace("\\", "/")), out ex).Trim();
            if (ex != 0 || o.Length == 0)
            {
                // manual fallback  C:\x\y -> /mnt/c/x/y
                string p = winPath.Replace("\\", "/");
                if (p.Length > 2 && p[1] == ':') return "/mnt/" + char.ToLower(p[0]) + p.Substring(2);
                return p;
            }
            return o.Split('\n')[0].Trim();
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        public static void DarkTitleBar(IntPtr h)
        {
            try { int v = 1; DwmSetWindowAttribute(h, 20, ref v, 4); DwmSetWindowAttribute(h, 19, ref v, 4); } catch { }
        }
    }

    // ------------------------------------------------------------------ inspector
    static class Inspector
    {
        public static IsoInfo Inspect(string path, Action<string> log)
        {
            IsoInfo info = new IsoInfo();
            info.Path = path;
            try { info.SizeBytes = new FileInfo(path).Length; } catch { }
            string drive = Sys.MountIso(path);
            if (drive == null) { info.Supported = false; info.Note = "Could not mount this image."; return info; }
            try
            {
                string r = drive + "\\";
                int ex;
                string lab = Sys.PS("(Get-Volume -DriveLetter '" + drive[0] + "').FileSystemLabel", out ex).Trim();
                info.Label = lab;

                string wim = Path_(r, "sources\\install.wim");
                string esd = Path_(r, "sources\\install.esd");
                string swm = Path_(r, "sources\\install.swm");
                info.HasUefi = File.Exists(Path_(r, "efi\\microsoft\\boot\\bcd"));

                if (wim != null || esd != null || swm != null)
                {
                    info.Kind = IsoKind.Windows;
                    if (swm != null && wim == null && esd == null)
                    {
                        info.Supported = false;
                        info.Note = "Already split (install.swm). Use an ISO with install.wim or install.esd.";
                        return info;
                    }
                    string f = wim ?? esd;
                    info.InstallFile = System.IO.Path.GetFileName(f);
                    info.InstallBytes = new FileInfo(f).Length;
                    ReadEditions(info, f, log);
                }
                else if (InspectExtended(r, info))
                {
                    if (info.Product.Length == 0) info.Product = info.Label;
                }
                else if (Directory.Exists(Path_(r, "casper") ?? "?") || Directory.Exists(Path_(r, "live") ?? "?") || File.Exists(Path_(r, ".disk\\info") ?? "?"))
                {
                    info.Kind = IsoKind.Linux;
                    string dir = Path_(r, "casper") != null ? "casper" : (Path_(r, "live") != null ? "live" : null);
                    if (dir == null)
                    {
                        info.Supported = false;
                        info.Note = "Unsupported Linux layout. Ubuntu-family (casper) and Debian-family (live) live ISOs work.";
                    }
                    else
                    {
                        info.LinuxDir = dir;
                        string[] files = Directory.GetFiles(Path_(r, dir));
                        List<string> names = files.Select(x => System.IO.Path.GetFileName(x)).ToList();
                        string k = names.FirstOrDefault(x => x.StartsWith("vmlinuz", StringComparison.OrdinalIgnoreCase));
                        string i = names.FirstOrDefault(x => x.StartsWith("initrd", StringComparison.OrdinalIgnoreCase));
                        if (k == null || i == null)
                        {
                            info.Supported = false;
                            info.Note = "No kernel/initrd found in /" + dir + ".";
                        }
                        else { info.KernelFile = k; info.InitrdFile = i; }
                        string di = Path_(r, ".disk\\info");
                        if (di != null)
                        {
                            try { string t = File.ReadAllText(di).Trim(); if (t.Length > 0) info.Product = t.Split('\n')[0].Trim(); } catch { }
                        }
                        if (info.Product.Length == 0) info.Product = info.Label;
                    }
                }
                else if (Path_(r, "sources\\boot.wim") != null)
                {
                    info.Kind = IsoKind.WinPE;
                    if (Path_(r, "boot\\boot.sdi") == null || Path_(r, "boot\\bcd") == null || Path_(r, "bootmgr") == null)
                    {
                        info.Supported = false;
                        info.Note = "WinPE ISO is missing bootmgr / boot\\bcd / boot\\boot.sdi.";
                    }
                }
                else
                {
                    info.Kind = IsoKind.Unknown;
                    info.Supported = false;
                    info.Note = "Not recognised as Windows, WinPE or an Ubuntu-family live ISO.";
                }
            }
            catch (Exception e)
            {
                info.Supported = false;
                info.Note = "Error while reading: " + e.Message;
            }
            finally { Sys.DismountIso(path); }
            return info;
        }

        // Detect complete live layouts before accepting them. Installer-only media
        // and network-only recipes need different boot arguments and are excluded.
        static bool InspectExtended(string root, IsoInfo info)
        {
            string px = "images\\pxeboot";
            if (Path_(root, "LiveOS\\squashfs.img") != null &&
                Path_(root, px + "\\vmlinuz") != null && Path_(root, px + "\\initrd.img") != null)
            {
                info.Kind = IsoKind.Linux;
                info.Layout = "dracut";
                info.KernelPath = "images/pxeboot/vmlinuz";
                info.InitrdPath = "images/pxeboot/initrd.img";
                return true;
            }
            foreach (string basePath in Directory.GetDirectories(root))
            {
                string baseName = System.IO.Path.GetFileName(basePath);
                if (!Regex.IsMatch(baseName, @"^[A-Za-z0-9_-]+$")) continue;
                foreach (string arch in new string[] { "x86_64", "i686" })
                {
                    string archDir = System.IO.Path.Combine(basePath, arch);
                    if (!Directory.Exists(archDir)) continue;
                    bool archiso = File.Exists(System.IO.Path.Combine(archDir, "airootfs.sfs")) ||
                        File.Exists(System.IO.Path.Combine(archDir, "airootfs.erofs"));
                    bool miso = File.Exists(System.IO.Path.Combine(archDir, "rootfs.sfs")) ||
                        File.Exists(System.IO.Path.Combine(archDir, "livefs.sfs")) ||
                        File.Exists(System.IO.Path.Combine(archDir, "desktopfs.sfs"));
                    if (!archiso && !miso) continue;
                    string boot = archiso ? System.IO.Path.Combine(basePath, "boot", arch) : System.IO.Path.Combine(root, "boot");
                    if (!Directory.Exists(boot)) continue;
                    string[] names = Directory.GetFiles(boot).Select(System.IO.Path.GetFileName).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
                    foreach (string kernel in names.Where(x => x.StartsWith("vmlinuz", StringComparison.OrdinalIgnoreCase)))
                    {
                        string suffix = kernel.Substring(7);
                        string init = names.FirstOrDefault(x => string.Equals(x, "initramfs" + suffix + ".img", StringComparison.OrdinalIgnoreCase))
                            ?? names.FirstOrDefault(x => string.Equals(x, "initramfs.img", StringComparison.OrdinalIgnoreCase));
                        if (init == null || !Regex.IsMatch(kernel + init, @"^[A-Za-z0-9_.-]+$")) continue;
                        info.Kind = IsoKind.Linux;
                        info.Layout = archiso ? "archiso" : "miso";
                        info.BaseDir = baseName;
                        info.KernelPath = (archiso ? baseName + "/boot/" + arch : "boot") + "/" + kernel;
                        info.InitrdPath = (archiso ? baseName + "/boot/" + arch : "boot") + "/" + init;
                        return true;
                    }
                }
            }
            return false;
        }

        static string Path_(string root, string rel)
        {
            string p = System.IO.Path.Combine(root, rel);
            return (File.Exists(p) || Directory.Exists(p)) ? p : null;
        }

        static void ReadEditions(IsoInfo info, string file, Action<string> log)
        {
            int ex;
            string o = Sys.Capture("dism.exe", "/English /Get-WimInfo /WimFile:" + Sys.Q(file), out ex);
            if (ex != 0)
            {
                info.Supported = false;
                info.Note = "DISM could not read the image (exit " + ex + ").";
                return;
            }
            Edition cur = null;
            foreach (string raw in o.Split('\n'))
            {
                string line = raw.Trim();
                Match m = Regex.Match(line, @"^Index\s*:\s*(\d+)");
                if (m.Success) { cur = new Edition(); cur.Iso = info; cur.Index = int.Parse(m.Groups[1].Value); info.Editions.Add(cur); continue; }
                if (cur == null) continue;
                m = Regex.Match(line, @"^Name\s*:\s*(.+)$");
                if (m.Success) { cur.Name = m.Groups[1].Value.Trim(); continue; }
                m = Regex.Match(line, @"^Size\s*:\s*([\d,\.]+)\s*bytes");
                if (m.Success) { long.TryParse(m.Groups[1].Value.Replace(",", "").Replace(".", ""), out cur.Size); continue; }
            }
            if (info.Editions.Count == 0) { info.Supported = false; info.Note = "No editions found."; return; }

            // version / architecture from the first index
            string d = Sys.Capture("dism.exe", "/English /Get-WimInfo /WimFile:" + Sys.Q(file) + " /Index:" + info.Editions[0].Index, out ex);
            Match vm = Regex.Match(d, @"Version\s*:\s*(\d+)\.(\d+)\.(\d+)");
            Match am = Regex.Match(d, @"Architecture\s*:\s*(\S+)");
            string arch = am.Success ? am.Groups[1].Value : "";
            if (vm.Success)
            {
                int maj = int.Parse(vm.Groups[1].Value), min = int.Parse(vm.Groups[2].Value), bld = int.Parse(vm.Groups[3].Value);
                info.Build = maj + "." + min + "." + bld;
                if (maj == 10 && bld >= 22000) info.Product = "Windows 11";
                else if (maj == 10) info.Product = "Windows 10";
                else if (maj == 6 && min == 3) info.Product = "Windows 8.1";
                else if (maj == 6 && min == 2) info.Product = "Windows 8";
                else if (maj == 6 && min == 1) info.Product = "Windows 7";
                else if (maj == 6 && min == 0) info.Product = "Windows Vista";
                else info.Product = "Windows " + info.Build;
            }
            else info.Product = "Windows";
            foreach (Edition e in info.Editions)
            {
                e.Arch = arch;
                // default: tick Pro (but not "Pro N", "Pro for Workstations", "Pro Education") only
                e.Selected = Regex.IsMatch(e.Name ?? "", @"\b(Pro|Professional)$", RegexOptions.IgnoreCase);
            }
            if (!info.Editions.Any(e => e.Selected)) { /* leave all unticked */ }
        }
    }

    // ------------------------------------------------------------------ theme
    static class Theme
    {
        public static Color Bg = Color.FromArgb(18, 20, 24);
        public static Color Panel = Color.FromArgb(28, 31, 37);
        public static Color Card = Color.FromArgb(34, 38, 46);
        public static Color CardHi = Color.FromArgb(44, 50, 62);
        public static Color Line = Color.FromArgb(52, 58, 70);
        public static Color Text = Color.FromArgb(230, 233, 238);
        public static Color Muted = Color.FromArgb(142, 150, 164);
        public static Color Accent = Color.FromArgb(76, 141, 255);
        public static Color AccentHi = Color.FromArgb(104, 161, 255);
        public static Color Ok = Color.FromArgb(61, 220, 151);
        public static Color Warn = Color.FromArgb(255, 180, 84);
        public static Color Err = Color.FromArgb(255, 107, 107);
        public static Font Base = new Font("Segoe UI", 9.5f);
        public static Font Bold = new Font("Segoe UI Semibold", 10f);
        public static Font Title = new Font("Segoe UI Semibold", 17f);
        public static Font Small = new Font("Segoe UI", 8.5f);
        public static Font Mono = new Font("Consolas", 9f);
    }

    class FlatButton : Button
    {
        public bool Primary;
        Color norm, hover;
        public FlatButton(string text, bool primary)
        {
            Text = text; Primary = primary;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Font = Theme.Bold;
            ForeColor = Color.White;
            Cursor = Cursors.Hand;
            Height = 36;
            norm = primary ? Theme.Accent : Theme.CardHi;
            hover = primary ? Theme.AccentHi : Theme.Line;
            BackColor = norm;
            FlatAppearance.MouseOverBackColor = hover;
            FlatAppearance.MouseDownBackColor = norm;
            UseVisualStyleBackColor = false;
        }
        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            BackColor = Enabled ? norm : Color.FromArgb(40, 44, 52);
            ForeColor = Enabled ? Color.White : Theme.Muted;
        }
    }

    class Meter : Control
    {
        public long Value, Max;
        public Meter() { DoubleBuffered = true; Height = 14; }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Panel);
            Rectangle r = new Rectangle(0, 2, Width - 1, Height - 5);
            using (GraphicsPath p = Round(r, 5)) using (SolidBrush b = new SolidBrush(Theme.Line)) g.FillPath(b, p);
            if (Max > 0 && Value > 0)
            {
                double f = Math.Min(1.0, (double)Value / Max);
                Rectangle fr = new Rectangle(0, 2, Math.Max(8, (int)(r.Width * f)), r.Height);
                Color c = Value > Max ? Theme.Err : (f > 0.92 ? Theme.Warn : Theme.Ok);
                using (GraphicsPath p = Round(fr, 5)) using (SolidBrush b = new SolidBrush(c)) g.FillPath(b, p);
            }
        }
        public static GraphicsPath Round(Rectangle r, int rad)
        {
            GraphicsPath p = new GraphicsPath();
            int d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    class Badge : Label
    {
        public Badge(string text, Color c)
        {
            Text = text; AutoSize = true; Font = Theme.Small; ForeColor = c;
            BackColor = Color.FromArgb(Theme.Card.R + (c.R - Theme.Card.R) * 22 / 100, Theme.Card.G + (c.G - Theme.Card.G) * 22 / 100, Theme.Card.B + (c.B - Theme.Card.B) * 22 / 100);
            Padding = new Padding(6, 1, 6, 1);
            Margin = new Padding(0, 0, 6, 0);
        }
    }

    class Card : Panel
    {
        public IsoInfo Info;
        public bool Highlight;
        public Card() { DoubleBuffered = true; ResizeRedraw = true; }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Panel);
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath p = Meter.Round(r, 8))
            {
                using (SolidBrush b = new SolidBrush(Theme.Card)) g.FillPath(b, p);
                using (Pen pen = new Pen(Highlight ? Theme.Accent : Theme.Line, Highlight ? 1.6f : 1f)) g.DrawPath(pen, p);
            }
        }
    }

    static class UpdateManager
    {
        const string ReleaseApi = "https://api.github.com/repos/rhuda21/BootDiskBuilder/releases/latest";
        const string ExecutableAsset = "BootDiskBuilder.exe";
        const string ChecksumAsset = "BootDiskBuilder.exe.sha256";
        const long MaxDownloadBytes = 104857600;

        public sealed class Release
        {
            public Version Version;
            public Uri ExecutableUrl;
            public Uri ChecksumUrl;
        }

        static string ReadUrl(Uri uri, string accept)
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(uri);
            request.UserAgent = "BootDiskBuilder";
            request.Accept = accept;
            request.Timeout = 30000;
            request.ReadWriteTimeout = 30000;
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                return reader.ReadToEnd();
        }

        static string GetString(Dictionary<string, object> values, string key)
        {
            object value;
            return values.TryGetValue(key, out value) ? value as string : null;
        }

        static Uri GetAssetUrl(Dictionary<string, object> asset)
        {
            string value = GetString(asset, "browser_download_url");
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) ||
                uri.Scheme != Uri.UriSchemeHttps ||
                !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The update release contains an invalid download URL.");
            return uri;
        }

        public static Release GetLatestRelease()
        {
            string json;
            try { json = ReadUrl(new Uri(ReleaseApi), "application/vnd.github+json"); }
            catch (WebException e)
            {
                HttpWebResponse response = e.Response as HttpWebResponse;
                if (response != null && response.StatusCode == HttpStatusCode.NotFound) return null;
                throw;
            }

            Dictionary<string, object> values = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
            string tag = GetString(values, "tag_name");
            if (string.IsNullOrEmpty(tag)) throw new InvalidOperationException("The latest GitHub release has no version tag.");
            if (tag.StartsWith("v", StringComparison.OrdinalIgnoreCase)) tag = tag.Substring(1);
            Version version;
            if (!Version.TryParse(tag, out version))
                throw new InvalidOperationException("The latest release tag is not a valid version (expected v1.2.3).");

            object rawAssets;
            IEnumerable assets = values.TryGetValue("assets", out rawAssets) ? rawAssets as IEnumerable : null;
            Uri executable = null, checksum = null;
            if (assets != null)
            {
                foreach (object rawAsset in assets)
                {
                    Dictionary<string, object> asset = rawAsset as Dictionary<string, object>;
                    if (asset == null) continue;
                    string name = GetString(asset, "name");
                    if (string.Equals(name, ExecutableAsset, StringComparison.OrdinalIgnoreCase))
                        executable = GetAssetUrl(asset);
                    else if (string.Equals(name, ChecksumAsset, StringComparison.OrdinalIgnoreCase))
                        checksum = GetAssetUrl(asset);
                }
            }
            if (executable == null || checksum == null)
                throw new InvalidOperationException("The latest release must include BootDiskBuilder.exe and BootDiskBuilder.exe.sha256.");

            return new Release { Version = version, ExecutableUrl = executable, ChecksumUrl = checksum };
        }

        static void Download(Uri uri, string path)
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(uri);
            request.UserAgent = "BootDiskBuilder";
            request.Timeout = 30000;
            request.ReadWriteTimeout = 30000;
            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (Stream input = response.GetResponseStream())
            using (FileStream output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > MaxDownloadBytes) throw new InvalidOperationException("The update executable exceeds the 100 MB download limit.");
                    output.Write(buffer, 0, read);
                }
                if (total == 0) throw new InvalidOperationException("The downloaded update is empty.");
            }
        }

        public static void DownloadAndVerify(Release release, string path)
        {
            string checksumText = ReadUrl(release.ChecksumUrl, "application/octet-stream");
            Match match = Regex.Match(checksumText, @"\b[0-9a-fA-F]{64}\b");
            if (!match.Success) throw new InvalidOperationException("The release checksum file does not contain a SHA-256 hash.");

            Download(release.ExecutableUrl, path);
            using (FileStream stream = File.OpenRead(path))
            using (SHA256 sha = SHA256.Create())
            {
                string actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
                if (!string.Equals(actual, match.Value, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The downloaded executable failed its SHA-256 check.");
            }
        }

        static string Quote(string value) { return "\"" + value.Replace("\"", "\\\"") + "\""; }

        public static void StartApplyProcess(int processId, string stagedPath, string targetPath)
        {
            string helper = Path.Combine(Path.GetTempPath(), "BootDiskBuilder-Updater-" + Guid.NewGuid().ToString("N") + ".exe");
            File.Copy(Application.ExecutablePath, helper);
            ProcessStartInfo start = new ProcessStartInfo();
            start.FileName = helper;
            start.Arguments = "--apply-update " + processId + " " + Quote(stagedPath) + " " + Quote(targetPath);
            start.WorkingDirectory = Path.GetDirectoryName(targetPath);
            start.UseShellExecute = true;
            try { Process.Start(start); }
            catch (Exception startError)
            {
                try { File.Delete(helper); }
                catch (Exception cleanupError) { throw new AggregateException(startError, cleanupError); }
                throw;
            }
        }

        public static void ApplyUpdate(string[] args)
        {
            try
            {
                int processId;
                if (args.Length != 4 || !int.TryParse(args[1], out processId))
                    throw new InvalidOperationException("Invalid update-helper arguments.");
                string stagedPath = Path.GetFullPath(args[2]);
                string targetPath = Path.GetFullPath(args[3]);
                if (!File.Exists(stagedPath) || !File.Exists(targetPath))
                    throw new FileNotFoundException("The update file or application executable is missing.");

                try
                {
                    using (Process previous = Process.GetProcessById(processId))
                        if (!previous.WaitForExit(60000))
                            throw new TimeoutException("BootDisk Builder did not close in time to apply the update.");
                }
                catch (ArgumentException) { }

                string backupPath = targetPath + ".update-backup";
                if (File.Exists(backupPath)) File.Delete(backupPath);
                File.Replace(stagedPath, targetPath, backupPath);
                Process.Start(targetPath);
                File.Delete(backupPath);
            }
            catch (Exception e)
            {
                MessageBox.Show("Could not install the update:\r\n" + e.Message, "BootDisk Builder update", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    static class BundledBuilderScript
    {
        const string ResourceName = "BootDiskBuilder.build_iso_shell_uefi.sh";

        public static string Extract()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(localAppData))
                throw new InvalidOperationException("Windows did not provide a Local AppData folder.");

            string version = typeof(BundledBuilderScript).Assembly.GetName().Version.ToString();
            string directory = Path.Combine(localAppData, "BootDiskBuilder", "scripts", version);
            Directory.CreateDirectory(directory);

            using (Stream source = typeof(BundledBuilderScript).Assembly.GetManifestResourceStream(ResourceName))
            {
                if (source == null)
                    throw new InvalidOperationException("The ISO builder script is missing from this executable. Rebuild it with build.bat.");

                string destinationPath = Path.Combine(directory, "build_iso_shell_uefi.sh");
                using (FileStream destination = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    source.CopyTo(destination);
            }
            return directory;
        }
    }

    // ------------------------------------------------------------------ main form
    class MainForm : Form
    {
        long Limit = 25025314816L;
        string LimitName = "25 GB BD-R/RE";
        ComboBox cmbDisc;
        static readonly string[] DiscNames = { "DVD 4.7 GB", "DVD DL 8.5 GB", "BD-R/RE 25 GB", "BD-R DL 50 GB", "BD-XL 100 GB", "No limit" };
        static readonly long[] DiscSizes = { 4700000000L, 8540000000L, 25025314816L, 50050629632L, 100103356416L, long.MaxValue };

        List<IsoInfo> isos = new List<IsoInfo>();
        Panel cards;
        TextBox txtWork, txtOut, txtScripts;
        CheckBox chkQuick, chkCleanup;
        Label lblSummary, lblSize, lblHint;
        Meter meter;
        RichTextBox log;
        FlatButton btnBuild, btnBurn, btnCancel;
        ProgressBar bar;
        ComboBox cmbDrive;
        Thread worker;
        volatile bool cancel;
        Process[] curProc = new Process[1];
        bool busy;
        string lastIso;

        public MainForm(string bundledScriptsDir)
        {
            Text = "BootDisk Builder";
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Size = new Size(1200, 900);
            MinimumSize = new Size(1000, 720);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.Bg; ForeColor = Theme.Text; Font = Theme.Base;
            AllowDrop = true;
            DragEnter += delegate(object s, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            DragDrop += delegate(object s, DragEventArgs e) { AddIsos((string[])e.Data.GetData(DataFormats.FileDrop)); };
            HandleCreated += delegate { Sys.DarkTitleBar(Handle); };

            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill; root.ColumnCount = 1; root.RowCount = 3;
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 78));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 170));
            Controls.Add(root);

            // header
            Panel head = new Panel(); head.Dock = DockStyle.Fill; head.BackColor = Theme.Panel; head.Padding = new Padding(22, 12, 22, 8);
            Label t = new Label(); t.Text = "BootDisk Builder"; t.Font = Theme.Title; t.AutoSize = true; t.Location = new Point(20, 8); t.ForeColor = Theme.Text;
            Label st = new Label(); st.Text = "Add ISOs  \u2192  pick editions and the boot base  \u2192  build one multi-boot disc (BIOS + UEFI)"; st.Font = Theme.Base; st.ForeColor = Theme.Muted; st.AutoSize = true; st.Location = new Point(23, 46);
            head.Controls.Add(t); head.Controls.Add(st);
            root.Controls.Add(head, 0, 0);

            // body
            TableLayoutPanel body = new TableLayoutPanel();
            body.Dock = DockStyle.Fill; body.ColumnCount = 2; body.RowCount = 1; body.Padding = new Padding(16, 14, 16, 8);
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
            root.Controls.Add(body, 0, 1);

            // left: ISO list
            Panel left = new Panel(); left.Dock = DockStyle.Fill; left.Padding = new Padding(0, 0, 12, 0);
            Label l1 = new Label(); l1.Text = "ISO images"; l1.Font = Theme.Bold; l1.AutoSize = true; l1.Location = new Point(0, 4);
            FlatButton add = new FlatButton("Add ISOs\u2026", true); add.Width = 120; add.Location = new Point(0, 30);
            add.Click += delegate { OnAdd(); };
            FlatButton clr = new FlatButton("Clear", false); clr.Width = 80; clr.Location = new Point(128, 30);
            clr.Click += delegate { if (busy) return; isos.Clear(); RebuildCards(); };
            cards = new Panel();
            cards.Location = new Point(0, 74); cards.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            cards.AutoScroll = true; cards.TabStop = true; cards.BackColor = Theme.Bg;
            cards.MouseEnter += delegate { cards.Focus(); };
            left.Controls.Add(l1); left.Controls.Add(add); left.Controls.Add(clr); left.Controls.Add(cards);
            left.Resize += delegate { cards.Size = new Size(left.ClientSize.Width - 12, Math.Max(50, left.ClientSize.Height - 78)); FitCards(); };
            body.Controls.Add(left, 0, 0);

            // right: plan + settings
            Panel right = new Panel(); right.Size = new Size(470, 700); right.BackColor = Theme.Panel; right.AutoScroll = true;
            int y = 10;
            Label r1 = new Label(); r1.Text = "Disc plan"; r1.Font = Theme.Bold; r1.AutoSize = true; r1.Location = new Point(18, y);
            right.Controls.Add(r1); y += 28;
            lblSummary = new Label(); lblSummary.AutoSize = false; lblSummary.Size = new Size(420, 84); lblSummary.Location = new Point(18, y); lblSummary.ForeColor = Theme.Text;
            lblSummary.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            right.Controls.Add(lblSummary); y += 88;
            lblSize = new Label(); lblSize.AutoSize = true; lblSize.Location = new Point(18, y); lblSize.Font = Theme.Bold;
            right.Controls.Add(lblSize); y += 24;
            meter = new Meter(); meter.Location = new Point(18, y); meter.Width = 420; meter.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            right.Controls.Add(meter); y += 22;
            lblHint = new Label(); lblHint.AutoSize = false; lblHint.Size = new Size(420, 34); lblHint.Location = new Point(18, y); lblHint.ForeColor = Theme.Muted; lblHint.Font = Theme.Small;
            lblHint.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            right.Controls.Add(lblHint); y += 40;

            Label dl = new Label(); dl.Text = "Disc type (size limit)"; dl.AutoSize = true; dl.Location = new Point(18, y); dl.ForeColor = Theme.Muted; dl.Font = Theme.Small; right.Controls.Add(dl);
            cmbDisc = new ComboBox(); cmbDisc.DropDownStyle = ComboBoxStyle.DropDownList; cmbDisc.Location = new Point(18, y + 18); cmbDisc.Width = 200; cmbDisc.FlatStyle = FlatStyle.Flat; cmbDisc.BackColor = Theme.CardHi; cmbDisc.ForeColor = Theme.Text;
            foreach (string dn in DiscNames) cmbDisc.Items.Add(dn);
            cmbDisc.SelectedIndex = 2;
            cmbDisc.SelectedIndexChanged += delegate { Limit = DiscSizes[cmbDisc.SelectedIndex]; LimitName = DiscNames[cmbDisc.SelectedIndex]; RefreshPlan(); };
            right.Controls.Add(cmbDisc); y += 50;
            txtWork = AddPathRow(right, "Work folder (needs ~20 GB free)", @"C:\BootDisk_Build", ref y, delegate { PickFolder(txtWork); });
            txtOut = AddPathRow(right, "Save ISO as", @"E:\Master_MultiBoot.iso", ref y, delegate { PickSave(); });
            txtScripts = AddPathRow(right, "Builder script folder", bundledScriptsDir, ref y, delegate { PickFolder(txtScripts); });

            chkQuick = new CheckBox(); chkQuick.Text = "Quick test build (skips install image and Linux squashfs, ~2 GB)"; chkQuick.AutoSize = true; chkQuick.Location = new Point(18, y); chkQuick.ForeColor = Theme.Text;
            chkQuick.CheckedChanged += delegate { RefreshPlan(); };
            right.Controls.Add(chkQuick); y += 26;
            chkCleanup = new CheckBox(); chkCleanup.Text = "Delete the work folder after a successful build"; chkCleanup.AutoSize = true; chkCleanup.Location = new Point(18, y); chkCleanup.ForeColor = Theme.Text;
            right.Controls.Add(chkCleanup); y += 36;

            btnBuild = new FlatButton("Build disc image", true); btnBuild.Location = new Point(18, y); btnBuild.Width = 170; btnBuild.Enabled = false;
            btnBuild.Click += delegate { StartBuild(); };
            btnCancel = new FlatButton("Cancel", false); btnCancel.Location = new Point(196, y); btnCancel.Width = 90; btnCancel.Visible = false;
            btnCancel.Click += delegate { cancel = true; try { Process p = curProc[0]; if (p != null && !p.HasExited) p.Kill(); } catch { } };
            right.Controls.Add(btnBuild); right.Controls.Add(btnCancel); y += 48;

            Label b1 = new Label(); b1.Text = "Burn"; b1.Font = Theme.Bold; b1.AutoSize = true; b1.Location = new Point(18, y); right.Controls.Add(b1);
            cmbDrive = new ComboBox(); cmbDrive.DropDownStyle = ComboBoxStyle.DropDownList; cmbDrive.Location = new Point(18, y + 26); cmbDrive.Width = 200; cmbDrive.FlatStyle = FlatStyle.Flat;
            cmbDrive.BackColor = Theme.CardHi; cmbDrive.ForeColor = Theme.Text;
            right.Controls.Add(cmbDrive);
            btnBurn = new FlatButton("Burn to disc\u2026", false); btnBurn.Location = new Point(226, y + 22); btnBurn.Width = 150; btnBurn.Enabled = false;
            btnBurn.Click += delegate { Burn(); };
            right.Controls.Add(btnBurn);
            right.Dock = DockStyle.Fill;
            body.Controls.Add(right, 1, 0);

            // bottom: log
            Panel bottom = new Panel(); bottom.Dock = DockStyle.Fill; bottom.Padding = new Padding(16, 0, 16, 14);
            bar = new ProgressBar(); bar.Dock = DockStyle.Top; bar.Height = 6; bar.Style = ProgressBarStyle.Continuous;
            log = new RichTextBox(); log.Dock = DockStyle.Fill; log.ReadOnly = true; log.BackColor = Color.FromArgb(12, 14, 17); log.ForeColor = Theme.Text; log.Font = Theme.Mono; log.BorderStyle = BorderStyle.None;
            bottom.Controls.Add(log); bottom.Controls.Add(bar);
            root.Controls.Add(bottom, 0, 2);
            body.BringToFront();

            LoadDrives();
            Log("Ready. Add your Windows, WinPE and Linux ISOs. Run this tool as administrator (it asks automatically).", Theme.Muted);
            RefreshPlan();
            ThreadPool.QueueUserWorkItem(delegate { CheckForUpdates(); });
        }

        void CheckForUpdates()
        {
            try
            {
                UpdateManager.Release release = UpdateManager.GetLatestRelease();
                if (release == null || release.Version <= typeof(Program).Assembly.GetName().Version) return;
                UI(delegate
                {
                    if (IsDisposed) return;
                    if (busy)
                    {
                        Log("Update " + release.Version + " is available. Finish the current build and restart to install it.", Theme.Warn);
                        return;
                    }
                    DialogResult answer = MessageBox.Show(this,
                        "Version " + release.Version + " is available. Download and install it now?",
                        "BootDisk Builder update", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                    if (answer == DialogResult.Yes) ThreadPool.QueueUserWorkItem(delegate { DownloadAndInstallUpdate(release); });
                });
            }
            catch (Exception e)
            {
                UI(delegate { if (!IsDisposed) Log("Update check failed: " + e.Message, Theme.Warn); });
            }
        }

        void DownloadAndInstallUpdate(UpdateManager.Release release)
        {
            string targetPath = Application.ExecutablePath;
            string stagedPath = targetPath + ".update-" + System.Guid.NewGuid().ToString("N") + ".exe";
            try
            {
                UI(delegate { if (!IsDisposed) Log("Downloading update " + release.Version + " and verifying SHA-256\u2026", Theme.Accent); });
                UpdateManager.DownloadAndVerify(release, stagedPath);
                UpdateManager.StartApplyProcess(Process.GetCurrentProcess().Id, stagedPath, targetPath);
                UI(delegate
                {
                    if (!IsDisposed)
                    {
                        Log("Update verified. Restarting BootDisk Builder\u2026", Theme.Ok);
                        Close();
                    }
                });
            }
            catch (Exception e)
            {
                string message = e.Message;
                try { if (File.Exists(stagedPath)) File.Delete(stagedPath); }
                catch (Exception cleanupError) { message += " Could not remove the temporary download: " + cleanupError.Message; }
                UI(delegate { if (!IsDisposed) Log("Update failed: " + message, Theme.Err); });
            }
        }

        // ---------- small UI helpers
        TextBox AddPathRow(Panel parent, string label, string value, ref int y, EventHandler browse)
        {
            Label l = new Label(); l.Text = label; l.AutoSize = true; l.Location = new Point(18, y); l.ForeColor = Theme.Muted; l.Font = Theme.Small;
            parent.Controls.Add(l);
            TextBox tb = new TextBox(); tb.Text = value; tb.Location = new Point(18, y + 18); tb.Width = 364; tb.BorderStyle = BorderStyle.FixedSingle;
            tb.BackColor = Theme.CardHi; tb.ForeColor = Theme.Text; tb.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            parent.Controls.Add(tb);
            FlatButton b = new FlatButton("\u2026", false); b.Width = 40; b.Height = 26; b.Location = new Point(390, y + 16); b.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            b.Click += browse; parent.Controls.Add(b);
            y += 50;
            return tb;
        }

        void PickFolder(TextBox tb)
        {
            using (FolderBrowserDialog d = new FolderBrowserDialog()) { if (d.ShowDialog(this) == DialogResult.OK) tb.Text = d.SelectedPath; }
        }
        void PickSave()
        {
            using (SaveFileDialog d = new SaveFileDialog())
            {
                d.Filter = "ISO image (*.iso)|*.iso"; d.FileName = Path.GetFileName(txtOut.Text);
                if (d.ShowDialog(this) == DialogResult.OK) txtOut.Text = d.FileName;
            }
        }

        void LoadDrives()
        {
            cmbDrive.Items.Clear();
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                if (d.DriveType == DriveType.CDRom) cmbDrive.Items.Add(d.Name.Substring(0, 2));
            }
            if (cmbDrive.Items.Count > 0) cmbDrive.SelectedIndex = 0;
        }

        void Log(string s, Color c)
        {
            if (InvokeRequired) { BeginInvoke(new Action(delegate { Log(s, c); })); return; }
            log.SelectionStart = log.TextLength; log.SelectionColor = c;
            log.AppendText(s + "\n");
            log.SelectionStart = log.TextLength; log.ScrollToCaret();
            try { if (logFile != null) File.AppendAllText(logFile, s + Environment.NewLine); } catch { }
        }
        string logFile;
        void Log(string s) { Log(s, Theme.Text); }
        void UI(Action a) { if (InvokeRequired) Invoke(a); else a(); }

        // ---------- adding / inspecting
        void OnAdd()
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Filter = "ISO images (*.iso)|*.iso"; d.Multiselect = true;
                if (d.ShowDialog(this) == DialogResult.OK) AddIsos(d.FileNames);
            }
        }

        void AddIsos(string[] files)
        {
            if (busy) return;
            List<string> list = new List<string>();
            foreach (string f in files) if (f.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) && !isos.Any(x => string.Equals(x.Path, f, StringComparison.OrdinalIgnoreCase))) list.Add(f);
            if (list.Count == 0) return;
            SetBusy(true);
            Thread th = new Thread(delegate()
            {
                foreach (string f in list)
                {
                    Log("Reading " + Path.GetFileName(f) + " \u2026", Theme.Muted);
                    IsoInfo info = Inspector.Inspect(f, null);
                    UI(delegate { isos.Add(info); });
                    string what = info.Supported ? (info.Kind == IsoKind.Windows ? info.Product + ", " + info.Editions.Count + " editions" : info.Kind.ToString()) : "not usable: " + info.Note;
                    Log("  \u2192 " + what, info.Supported ? Theme.Ok : Theme.Warn);
                }
                UI(delegate
                {
                    // default boot base: a UEFI-ready Windows 10 if present (mixed 11/10/7 installs work best from the 10 boot files)
                    if (!isos.Any(x => x.IsBootBase))
                    {
                        IsoInfo best = isos.Where(x => x.Kind == IsoKind.Windows && x.Supported)
                            .OrderByDescending(x => x.HasUefi ? 1 : 0).ThenBy(x => x.Product == "Windows 10" ? 0 : 1).ThenBy(x => BuildNum(x)).FirstOrDefault();
                        if (best != null) best.IsBootBase = true;
                    }
                    RebuildCards(); SetBusy(false);
                });
            });
            th.IsBackground = true; th.Start();
        }

        static int BuildNum(IsoInfo i)
        {
            string[] p = (i.Build ?? "").Split('.');
            int v; if (p.Length == 3 && int.TryParse(p[2], out v)) return v; return 0;
        }

        void SetBusy(bool b)
        {
            busy = b;
            Cursor = b ? Cursors.WaitCursor : Cursors.Default;
            RefreshPlan();
        }

        // ---------- cards
        void RebuildCards()
        {
            cards.AutoScrollPosition = Point.Empty;
            cards.SuspendLayout();
            cards.Controls.Clear();
            int y = 0;
            foreach (IsoInfo i in isos)
            {
                Control card = MakeCard(i);
                y += card.Margin.Top;
                card.Location = new Point(0, y);
                cards.Controls.Add(card);
                y += card.Height + card.Margin.Bottom;
            }
            cards.AutoScrollMinSize = new Size(0, y + cards.ClientSize.Height);
            cards.ResumeLayout();
            FitCards();
            RefreshPlan();
        }

        void FitCards()
        {
            int w = Math.Max(300, cards.ClientSize.Width - 6);
            foreach (Control c in cards.Controls) c.Width = w;
        }

        Control MakeCard(IsoInfo info)
        {
            Card c = new Card(); c.Info = info; c.Margin = new Padding(0, 0, 0, 10); c.Highlight = info.IsBootBase;
            int y = 10;
            Label name = new Label(); name.Text = info.FileName; name.Font = Theme.Bold; name.AutoSize = true; name.Location = new Point(14, y); name.BackColor = Theme.Card;
            c.Controls.Add(name);
            Label x = new Label(); x.Text = "\u2715"; x.AutoSize = true; x.Cursor = Cursors.Hand; x.ForeColor = Theme.Muted; x.BackColor = Theme.Card; x.Font = Theme.Bold;
            x.Anchor = AnchorStyles.Top | AnchorStyles.Right; x.Location = new Point(300, y);
            x.Click += delegate { if (!busy) { isos.Remove(info); RebuildCards(); } };
            c.Controls.Add(x);
            c.Resize += delegate { x.Left = c.Width - 28; };
            y += 26;

            FlowLayoutPanel badges = new FlowLayoutPanel(); badges.AutoSize = false; badges.Size = new Size(540, 26); badges.Location = new Point(12, y); badges.BackColor = Theme.Card; badges.WrapContents = false;
            Color kc = info.Kind == IsoKind.Windows ? Theme.Accent : (info.Kind == IsoKind.Linux ? Theme.Warn : (info.Kind == IsoKind.WinPE ? Theme.Ok : Theme.Err));
            string kt = info.Kind == IsoKind.Windows ? (info.Product.Length > 0 ? info.Product : "Windows") : (info.Kind == IsoKind.Linux ? (info.Product.Length > 0 ? info.Product : "Linux live") : (info.Kind == IsoKind.WinPE ? "WinPE" : "Unknown"));
            badges.Controls.Add(new Badge(kt, kc));
            badges.Controls.Add(new Badge(Sys.FormatSize(info.SizeBytes), Theme.Muted));
            if (info.Kind == IsoKind.Windows && info.Supported) badges.Controls.Add(new Badge(info.HasUefi ? "UEFI ready" : "BIOS only", info.HasUefi ? Theme.Ok : Theme.Warn));
            if (info.Kind == IsoKind.Windows && info.Editions.Count > 0 && info.Editions[0].Arch.Length > 0) badges.Controls.Add(new Badge(info.Editions[0].Arch, Theme.Muted));
            c.Controls.Add(badges);
            y += 30;

            if (!info.Supported)
            {
                Label n = new Label(); n.Text = info.Note; n.ForeColor = Theme.Warn; n.AutoSize = false; n.Size = new Size(520, 34); n.Location = new Point(14, y); n.BackColor = Theme.Card;
                n.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
                c.Controls.Add(n); y += 38;
            }
            else if (info.Kind == IsoKind.Windows)
            {
                CheckBox rb = new CheckBox(); rb.Tag = "base"; rb.Font = Theme.Bold; rb.Text = "Use as the boot base (bootmgr, boot.wim, BCD, Setup files)"; rb.AutoSize = false; rb.Size = new Size(520, 24); rb.Location = new Point(14, y);
                rb.Checked = info.IsBootBase; rb.BackColor = Theme.Card; rb.ForeColor = Theme.Text;
                rb.CheckedChanged += delegate
                {
                    if (!rb.Checked) { if (info.IsBootBase) rb.Checked = true; return; }
                    foreach (IsoInfo o in isos) o.IsBootBase = (o == info);
                    foreach (Control cc2 in cards.Controls)
                        foreach (Control ch in cc2.Controls) { CheckBox r2 = ch as CheckBox; if (r2 != null && r2 != rb && "base".Equals(r2.Tag)) r2.Checked = false; }
                    foreach (Control cc in cards.Controls) { Card k = cc as Card; if (k != null) { k.Highlight = k.Info.IsBootBase; k.Invalidate(); } }
                    RefreshPlan();
                };
                c.Controls.Add(rb); y += 28;
                foreach (Edition ed in info.Editions)
                {
                    CheckBox cb = new CheckBox(); cb.AutoSize = false; cb.Size = new Size(520, 22); cb.Location = new Point(30, y); cb.BackColor = Theme.Card; cb.ForeColor = Theme.Text;
                    cb.Text = ed.Name + "   (" + Sys.FormatSize(ed.Size) + ")"; cb.Checked = ed.Selected;
                    Edition eref = ed;
                    cb.CheckedChanged += delegate { eref.Selected = cb.Checked; RefreshPlan(); };
                    c.Controls.Add(cb); y += 24;
                }
            }
            else
            {
                CheckBox cb = new CheckBox(); cb.AutoSize = false; cb.Size = new Size(520, 22); cb.Location = new Point(14, y); cb.BackColor = Theme.Card; cb.ForeColor = Theme.Text; cb.Checked = info.Include;
                cb.Text = info.Kind == IsoKind.Linux ? "Include on the disc (its own GRUB entry)" : "Include on the disc (WinPE entry in BIOS and UEFI menus)";
                cb.CheckedChanged += delegate { info.Include = cb.Checked; RefreshPlan(); };
                c.Controls.Add(cb); y += 28;
            }
            c.Height = y + 8;
            return c;
        }

        // ---------- plan / size
        long EstimateBytes()
        {
            IsoInfo bs = isos.FirstOrDefault(i => i.IsBootBase);
            long total = 0;
            if (bs != null) total = Math.Max(0, bs.SizeBytes - bs.InstallBytes);
            if (!chkQuick.Checked)
            {
                foreach (IsoInfo i in isos.Where(x => x.Kind == IsoKind.Windows && x.Supported))
                {
                    long all = i.Editions.Sum(e => e.Size);
                    if (all <= 0) continue;
                    double factor = i.InstallFile.EndsWith("esd", StringComparison.OrdinalIgnoreCase) ? 1.35 : 1.0;
                    foreach (Edition e in i.Editions.Where(e => e.Selected)) total += (long)(i.InstallBytes * factor * ((double)e.Size / all));
                }
                foreach (IsoInfo i in isos.Where(x => x.Kind == IsoKind.Linux && x.Supported && x.Include)) total += i.SizeBytes;
            }
            foreach (IsoInfo i in isos.Where(x => x.Kind == IsoKind.WinPE && x.Supported && x.Include)) total += i.SizeBytes;
            return total + 150L * 1048576; // GRUB, shell, boot images
        }

        void RefreshPlan()
        {
            if (lblSummary == null) return;
            IsoInfo bs = isos.FirstOrDefault(i => i.IsBootBase);
            int eds = isos.Where(i => i.Kind == IsoKind.Windows && i.Supported).Sum(i => i.Editions.Count(e => e.Selected));
            int nLin = isos.Count(i => i.Kind == IsoKind.Linux && i.Supported && i.Include);
            IsoInfo pe = isos.FirstOrDefault(i => i.Kind == IsoKind.WinPE && i.Supported && i.Include);
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("Boot base:  " + (bs != null ? bs.FileName : "(choose a Windows ISO)"));
            sb.AppendLine("Windows editions:  " + eds + " selected");
            sb.AppendLine("Linux:  " + (nLin == 0 ? "none" : nLin + " ISO" + (nLin > 1 ? "s" : "")));
            sb.AppendLine("WinPE:  " + (pe != null ? pe.FileName : "none"));
            lblSummary.Text = sb.ToString();
            long est = EstimateBytes();
            lblSize.Text = "Estimated size:  " + Sys.FormatSize(est) + (Limit == long.MaxValue ? "" : "  of  " + Sys.FormatSize(Limit) + "  (" + LimitName + ")");
            lblSize.ForeColor = est > Limit ? Theme.Err : Theme.Text;
            meter.Value = est; meter.Max = Limit == long.MaxValue ? Math.Max(est, 1) * 2 : Limit; meter.Invalidate();
            string hint = "";
            if (bs != null && !bs.HasUefi) hint = "This boot base has no UEFI BCD, so UEFI PCs cannot boot Windows from the disc. Pick a Windows 10/11 ISO as the base.";
            else if (est > Limit) hint = "Probably too big for this disc type. Untick some editions or ISOs, or pick a bigger disc.";
            else hint = "Estimates are rough (the install image is recompressed). The real size is checked after the build.";
            lblHint.Text = hint; lblHint.ForeColor = (bs != null && !bs.HasUefi) || est > Limit ? Theme.Warn : Theme.Muted;
            btnBuild.Enabled = !busy && bs != null && eds > 0;
            btnBurn.Enabled = !busy && lastIso != null && File.Exists(lastIso) && cmbDrive.Items.Count > 0;
        }

        // ---------- build
        class Step { public string Name; public Action Run; }

        void StartBuild()
        {
            if (busy) return;
            string work = txtWork.Text.Trim(), outIso = txtOut.Text.Trim(), scripts = txtScripts.Text.Trim();
            if (work.Length < 4 || outIso.Length < 4) { MessageBox.Show(this, "Set the work folder and the output ISO path.", "BootDisk Builder"); return; }
            if (!File.Exists(Path.Combine(scripts, "build_iso_shell_uefi.sh"))) { MessageBox.Show(this, "build_iso_shell_uefi.sh was not found in:\n" + scripts, "BootDisk Builder"); return; }
            if (Directory.Exists(work) && Directory.GetFileSystemEntries(work).Length > 0)
            {
                if (MessageBox.Show(this, "The work folder is not empty and will be deleted first:\n" + work + "\n\nContinue?", "BootDisk Builder", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }
            if (EstimateBytes() > Limit && MessageBox.Show(this, "The estimated size is larger than " + LimitName + ". Build anyway?", "BootDisk Builder", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            cancel = false;
            btnCancel.Visible = true;
            SetBusy(true);
            btnBuild.Enabled = false;
            bool quick = chkQuick.Checked, cleanup = chkCleanup.Checked;
            List<IsoInfo> snapshot = new List<IsoInfo>(isos);
            worker = new Thread(delegate() { RunBuild(snapshot, work, outIso, scripts, quick, cleanup); });
            worker.IsBackground = true; worker.Start();
        }

        void Progress(int pct, bool marquee)
        {
            UI(delegate
            {
                if (marquee) { bar.Style = ProgressBarStyle.Marquee; }
                else { bar.Style = ProgressBarStyle.Continuous; bar.Value = Math.Max(0, Math.Min(100, pct)); }
            });
        }

        int Exec(string file, string args, Encoding enc)
        {
            if (cancel) throw new OperationCanceledException();
            int rc = Sys.Run(file, args, delegate(string l) { Log("    " + l, Theme.Muted); }, enc, curProc);
            if (cancel) throw new OperationCanceledException();
            return rc;
        }

        void Need(bool ok, string msg) { if (!ok) throw new InvalidOperationException(msg); }

        void RunBuild(List<IsoInfo> list, string work, string outIso, string scripts, bool quick, bool cleanup)
        {
            DateTime t0 = DateTime.Now;
            List<string> mounted = new List<string>();
            try
            {
                IsoInfo bs = list.First(i => i.IsBootBase);
                List<IsoInfo> linuxList = list.Where(i => i.Kind == IsoKind.Linux && i.Supported && i.Include).ToList();
                IsoInfo pe = list.FirstOrDefault(i => i.Kind == IsoKind.WinPE && i.Supported && i.Include);
                List<IsoInfo> winIsos = list.Where(i => i.Kind == IsoKind.Windows && i.Supported && i.Editions.Any(e => e.Selected)).ToList();

                // ---- 0 checks
                Log("== Checking tools ==", Theme.Accent); Progress(0, true);
                int ex;
                EnsureWsl();
                string chk = Sys.Capture("wsl.exe", "-e bash -c \"for t in genisoimage xorriso grub-mkrescue mcopy mformat; do command -v $t >/dev/null || echo MISSING $t; done; test -f /usr/share/efi-shell-x64/shellx64.efi || echo MISSING efi-shell-x64\"", out ex);
                if (chk.Contains("MISSING"))
                {
                    Log("Installing missing WSL packages (" + chk.Replace("\r", "").Replace("\n", " ").Trim() + ") \u2026", Theme.Warn);
                    rc0(Exec("wsl.exe", "-u root bash -c \"apt-get update -qq && apt-get install -y genisoimage xorriso grub-pc-bin grub-efi-amd64-bin mtools efi-shell-x64 dosfstools\"", Encoding.UTF8), "apt install");
                }

                // ---- 1 work folder
                Log("== Preparing work folder ==", Theme.Accent);
                logFile = null;
                if (Directory.Exists(work)) { Exec("cmd.exe", "/c attrib -r " + Sys.Q(work + "\\*") + " /s /d", null); Exec("cmd.exe", "/c rmdir /s /q " + Sys.Q(work), null); }
                Directory.CreateDirectory(work);
                logFile = Path.Combine(work, "build.log");

                // ---- 2 boot base
                Log("== Copying boot base: " + bs.FileName + " ==", Theme.Accent); Progress(8, true);
                string d = Mount(bs, mounted);
                int rc = Exec("robocopy.exe", Sys.Q(d + "\\") + " " + Sys.Q(work) + " /E /XF install.wim install.esd install.swm /XD \"System Volume Information\" \"$RECYCLE.BIN\" /NFL /NDL /NJH /NJS /NP /R:1 /W:1", null);
                Need(rc < 8, "robocopy failed (" + rc + ").");
                Exec("cmd.exe", "/c attrib -r " + Sys.Q(work + "\\*") + " /s /d", null);
                Unmount(bs, mounted);
                Directory.CreateDirectory(Path.Combine(work, "sources"));

                // ---- 3 editions
                string destWim = Path.Combine(work, "sources", "install.wim");
                if (quick)
                {
                    Log("== Quick test: using a stand-in install.swm ==", Theme.Warn);
                    File.WriteAllText(Path.Combine(work, "sources", "install.swm"), "x");
                }
                else
                {
                    Log("== Merging Windows editions (DISM) ==", Theme.Accent);
                    int total = winIsos.Sum(i => i.Editions.Count(e => e.Selected)), done = 0;
                    foreach (IsoInfo wi in winIsos)
                    {
                        string dr = Mount(wi, mounted);
                        string src = Path.Combine(dr + "\\", "sources", wi.InstallFile);
                        foreach (Edition e in wi.Editions.Where(x => x.Selected))
                        {
                            Log("Exporting: " + e.Name + "  (" + wi.FileName + ", index " + e.Index + ")", Theme.Text);
                            Progress(10 + 45 * done / Math.Max(1, total), true);
                            rc = Exec("dism.exe", "/English /Export-Image /SourceImageFile:" + Sys.Q(src) + " /SourceIndex:" + e.Index + " /DestinationImageFile:" + Sys.Q(destWim) + " /DestinationName:" + Sys.Q(e.Name) + " /Compress:max", null);
                            Need(rc == 0, "DISM export failed for \"" + e.Name + "\" (exit " + rc + "). Is there enough free space on the drive of the work folder (and C:)?");
                            done++;
                        }
                        Unmount(wi, mounted);
                    }
                    Log("== Splitting install.wim for ISO9660 (3800 MB parts) ==", Theme.Accent);
                    Progress(60, true);
                    rc = Exec("dism.exe", "/English /Split-Image /ImageFile:" + Sys.Q(destWim) + " /SWMFile:" + Sys.Q(Path.Combine(work, "sources", "install.swm")) + " /FileSize:3800", null);
                    Need(rc == 0, "DISM split failed (exit " + rc + ").");
                    File.Delete(destWim);
                }

                // ---- 4 Linux (any number of ISOs; the first of each kind sits at the disc root, the rest get their own folder)
                List<string> rootUsed = new List<string>();
                int ln = 0;
                foreach (IsoInfo lin in linuxList)
                {
                    ln++;
                    if (lin.Layout.Length > 0)
                    {
                        lin.AtRoot = false;
                        string slug = Regex.Replace(Path.GetFileNameWithoutExtension(lin.FileName), "[^A-Za-z0-9]+", "-").Trim('-');
                        if (slug.Length > 24) slug = slug.Substring(0, 24);
                        lin.Slug = (slug.Length == 0 ? "live" : slug) + "-" + ln;
                        Log("== Copying Linux: " + lin.FileName + " (" + lin.Layout + ") ==", Theme.Accent);
                        string drive = Mount(lin, mounted);
                        string target = Path.Combine(work, "linux", lin.Slug);
                        string[] dirs = lin.Layout == "dracut" ? new string[] { "LiveOS", "images/pxeboot" } :
                            (lin.Layout == "miso" ? new string[] { lin.BaseDir, "boot" } : new string[] { lin.BaseDir });
                        foreach (string dir in dirs)
                        {
                            string source = Path.Combine(drive + "\\", dir.Replace('/', '\\'));
                            string destination = Path.Combine(target, dir.Replace('/', '\\'));
                            string exclude = quick ? " /XF *.sfs *.erofs squashfs.img" : "";
                            rc = Exec("robocopy.exe", Sys.Q(source) + " " + Sys.Q(destination) + " /E" + exclude + " /NFL /NDL /NJH /NJS /NP /R:1 /W:1", null);
                            Need(rc < 8, "robocopy " + dir + " failed (" + rc + ").");
                        }
                        Exec("cmd.exe", "/c attrib -r " + Sys.Q(work + "\\*") + " /s /d", null);
                        Unmount(lin, mounted);
                        continue;
                    }
                    if (!rootUsed.Contains(lin.LinuxDir)) { lin.AtRoot = true; rootUsed.Add(lin.LinuxDir); lin.Slug = ""; }
                    else
                    {
                        lin.AtRoot = false;
                        string sl = Regex.Replace(Path.GetFileNameWithoutExtension(lin.FileName), "[^A-Za-z0-9]+", "-").Trim('-');
                        if (sl.Length > 24) sl = sl.Substring(0, 24);
                        lin.Slug = sl + "-" + ln;
                    }
                    Log("== Copying Linux: " + lin.FileName + (lin.AtRoot ? "" : "  (to /linux/" + lin.Slug + ")") + " ==", Theme.Accent); Progress(68, true);
                    string ld = Mount(lin, mounted);
                    string xf = quick ? " /XF *.squashfs" : "";
                    string dest = lin.AtRoot ? Path.Combine(work, lin.LinuxDir) : Path.Combine(work, "linux", lin.Slug, lin.LinuxDir);
                    rc = Exec("robocopy.exe", Sys.Q(Path.Combine(ld + "\\", lin.LinuxDir)) + " " + Sys.Q(dest) + " /E" + xf + " /NFL /NDL /NJH /NJS /NP /R:1 /W:1", null);
                    Need(rc < 8, "robocopy " + lin.LinuxDir + " failed (" + rc + ").");
                    if (lin.AtRoot && lin.LinuxDir == "casper" && Directory.Exists(Path.Combine(ld + "\\", ".disk")))
                        Exec("robocopy.exe", Sys.Q(Path.Combine(ld + "\\", ".disk")) + " " + Sys.Q(Path.Combine(work, ".disk")) + " /E /NFL /NDL /NJH /NJS /NP /R:1 /W:1", null);
                    Exec("cmd.exe", "/c attrib -r " + Sys.Q(work + "\\*") + " /s /d", null);
                    Unmount(lin, mounted);
                }

                // ---- 5 WinPE
                bool havePE = false;
                if (pe != null)
                {
                    Log("== Copying WinPE: " + pe.FileName + " ==", Theme.Accent); Progress(78, true);
                    string pd = Mount(pe, mounted);
                    string pw = Path.Combine(work, "winpe");
                    CopyFile(Path.Combine(pd + "\\", "bootmgr"), Path.Combine(pw, "bootmgr"));
                    CopyFile(Path.Combine(pd + "\\", "boot", "bcd"), Path.Combine(pw, "boot", "bcd"));
                    CopyFile(Path.Combine(pd + "\\", "boot", "boot.sdi"), Path.Combine(pw, "boot", "boot.sdi"));
                    CopyFile(Path.Combine(pd + "\\", "sources", "boot.wim"), Path.Combine(pw, "sources", "boot.wim"));
                    Unmount(pe, mounted);
                    havePE = true;
                }

                // ---- 6 wimboot
                Log("== wimboot ==", Theme.Accent);
                string wb = Path.Combine(work, "boot", "wimboot");
                Directory.CreateDirectory(Path.Combine(work, "boot"));
                string cache = Path.Combine(scripts, "wimboot");
                if (!File.Exists(cache))
                {
                    Log("Downloading wimboot \u2026", Theme.Text);
                    string o = Sys.PS("[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12; Invoke-WebRequest -UseBasicParsing -Uri 'https://github.com/ipxe/wimboot/releases/latest/download/wimboot' -OutFile '" + cache.Replace("'", "''") + "'", out ex);
                    Need(File.Exists(cache) && new FileInfo(cache).Length > 10000, "Could not download wimboot. Put the file 'wimboot' (from github.com/ipxe/wimboot/releases) into " + scripts);
                }
                File.Copy(cache, wb, true);

                // ---- 7 GRUB menu
                Log("== Writing the GRUB menu ==", Theme.Accent); Progress(85, true);
                string cfg = MakeGrubCfg(bs, winIsos, linuxList, havePE);
                Directory.CreateDirectory(Path.Combine(work, "boot", "grub"));
                File.WriteAllText(Path.Combine(work, "boot", "grub", "grub.cfg"), cfg.Replace("\r\n", "\n"), new UTF8Encoding(false));

                // ---- 8 BCD
                Log("== Editing the Windows boot menu (BCD) ==", Theme.Accent);
                string bcd = Path.Combine(work, "efi", "microsoft", "boot", "bcd");
                Need(File.Exists(bcd), "The boot base has no efi\\microsoft\\boot\\bcd, so UEFI cannot boot Windows from it. Choose a Windows 10/11 ISO as the boot base.");
                EditBcd(bcd, bs, winIsos, havePE);

                // ---- 9 ISO via WSL
                Log("== Building the ISO (WSL) ==", Theme.Accent); Progress(90, true);
                string outDir = Path.GetDirectoryName(outIso);
                if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
                string wslSrc = Sys.ToWsl(work), wslIso = Sys.ToWsl(outIso), wslScript = Sys.ToWsl(Path.Combine(scripts, "build_iso_shell_uefi.sh"));
                string cmd = "SRC='" + wslSrc + "' ISO='" + wslIso + "' LABEL=MULTIBOOT bash '" + wslScript + "'";
                rc = Exec("wsl.exe", "-e bash -c \"" + cmd.Replace("\"", "\\\"") + "\"", Encoding.UTF8);
                Need(rc == 0, "The ISO build failed (exit " + rc + "). See the log above.");
                Need(File.Exists(outIso), "The ISO was not created: " + outIso);

                long size = new FileInfo(outIso).Length;
                Progress(100, false);
                bool fits = size <= Limit;
                Log("", Theme.Text);
                Log("DONE in " + (DateTime.Now - t0).ToString(@"mm\:ss") + ".  " + outIso + "  =  " + Sys.FormatSize(size) + (Limit == long.MaxValue ? "" : (fits ? "  (fits " + LimitName + ")" : "  (TOO BIG for " + LimitName + "!)")), fits ? Theme.Ok : Theme.Err);
                if (quick) Log("This was a quick test build: Windows cannot install and Lubuntu cannot reach the desktop from it.", Theme.Warn);
                lastIso = outIso;
                if (cleanup && !quick) { Exec("cmd.exe", "/c rmdir /s /q " + Sys.Q(work), null); }
            }
            catch (OperationCanceledException) { Log("Cancelled.", Theme.Warn); Progress(0, false); }
            catch (Exception e) { Log("ERROR: " + e.Message, Theme.Err); Progress(0, false); }
            finally
            {
                foreach (IsoInfo i in list) { try { Sys.DismountIso(i.Path); } catch { } }
                UI(delegate { btnCancel.Visible = false; SetBusy(false); LoadDrives(); RefreshPlan(); });
            }
        }

        bool WslOk()
        {
            try { int ex; Sys.Capture("wsl.exe", "-e true", out ex); return ex == 0; }
            catch { return false; }
        }

        void EnsureWsl()
        {
            if (WslOk()) return;
            Log("WSL is not ready. Installing WSL with Ubuntu (can take several minutes, needs internet) \u2026", Theme.Warn);
            try { Exec("wsl.exe", "--install -d Ubuntu --no-launch", Encoding.Unicode); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Log("wsl --install: " + e.Message, Theme.Warn); }
            if (WslOk()) return;
            // initialise the Ubuntu distro without asking for a user name (root only; the build runs as root anyway)
            foreach (string exe in new string[] { "ubuntu.exe", "ubuntu2404.exe", "ubuntu2204.exe" })
            {
                try { Log("Initialising Ubuntu (" + exe + ") \u2026", Theme.Muted); Exec(exe, "install --root", Encoding.Unicode); }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { continue; }
                if (WslOk()) return;
            }
            throw new InvalidOperationException("WSL was installed but Windows has to restart before it can be used. Restart the PC, then run this tool again (it will finish setting up Ubuntu).");
        }

        void rc0(int rc, string what) { if (rc != 0) throw new InvalidOperationException(what + " failed (exit " + rc + ")."); }

        string Mount(IsoInfo i, List<string> mounted)
        {
            Log("Mounting " + i.FileName, Theme.Muted);
            string d = Sys.MountIso(i.Path);
            Need(d != null, "Could not mount " + i.FileName);
            mounted.Add(i.Path);
            return d;
        }
        void Unmount(IsoInfo i, List<string> mounted) { Sys.DismountIso(i.Path); mounted.Remove(i.Path); }

        static void CopyFile(string from, string to)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            File.Copy(from, to, true);
            File.SetAttributes(to, FileAttributes.Normal);
        }

        string MakeGrubCfg(IsoInfo bs, List<IsoInfo> winIsos, List<IsoInfo> linuxList, bool havePE)
        {
            StringBuilder s = new StringBuilder();
            s.Append("set timeout=30\nset default=0\n\n");
            List<string> used = new List<string>();
            foreach (IsoInfo lin in linuxList)
            {
                string nm = lin.Product.Length > 0 ? lin.Product : Path.GetFileNameWithoutExtension(lin.FileName);
                nm = nm.Replace("\"", "").Replace("\\", "").Replace("$", "");
                string uniq = nm; int u = 2; while (used.Contains(uniq)) { uniq = nm + " (" + u + ")"; u++; }
                used.Add(uniq); nm = uniq;
                if (lin.Layout.Length > 0)
                {
                    string prefix = "/linux/" + lin.Slug + "/";
                    string args = lin.Layout == "dracut" ?
                        "root=live:CDLABEL=MULTIBOOT rd.live.image rd.live.dir=" + prefix.Trim('/') + "/LiveOS ro" :
                        (lin.Layout == "archiso" ? "archisobasedir=" : "misobasedir=") + prefix.Trim('/') + "/" + lin.BaseDir +
                        (lin.Layout == "archiso" ? " archisolabel=MULTIBOOT" : " misolabel=MULTIBOOT");
                    string kernel = prefix + lin.KernelPath;
                    string initrd = prefix + lin.InitrdPath;
                    foreach (bool safe in new bool[] { false, true })
                    {
                        s.Append("menuentry \"" + nm + (safe ? " (safe graphics)" : " (live)") + "\" {\n");
                        s.Append("    search --no-floppy --set=root --file " + kernel + "\n");
                        s.Append("    linux " + kernel + " " + args + (safe ? " nomodeset" : "") + "\n");
                        s.Append("    initrd " + initrd + "\n}\n\n");
                    }
                    continue;
                }
                string dirPath = lin.AtRoot ? "/" + lin.LinuxDir : "/linux/" + lin.Slug + "/" + lin.LinuxDir;
                string media = lin.AtRoot ? "" : " live-media-path=" + dirPath;
                string boot = lin.LinuxDir == "casper" ? "boot=casper" : "boot=live components";
                s.Append("menuentry \"" + nm + " (live)\" {\n    search --no-floppy --set=root --file " + dirPath + "/" + lin.KernelFile + "\n    linux " + dirPath + "/" + lin.KernelFile + " " + boot + media + " quiet splash ---\n    initrd " + dirPath + "/" + lin.InitrdFile + "\n}\n\n");
                s.Append("menuentry \"" + nm + " (safe graphics)\" {\n    search --no-floppy --set=root --file " + dirPath + "/" + lin.KernelFile + "\n    linux " + dirPath + "/" + lin.KernelFile + " " + boot + media + " nomodeset ---\n    initrd " + dirPath + "/" + lin.InitrdFile + "\n}\n\n");
            }
            string vers = string.Join(" / ", winIsos.Select(i => i.Product.Replace("Windows ", "")).Distinct().ToArray());
            s.Append("if [ \"$grub_platform\" = \"pc\" ]; then\n    insmod newc\n\n");
            s.Append("    menuentry \"Windows Setup (" + vers + ")\" {\n        search --no-floppy --set=root --file /sources/boot.wim\n        linux16 /boot/wimboot\n        initrd16 newc:bootmgr:/bootmgr \\\n                 newc:bcd:/boot/bcd \\\n                 newc:boot.sdi:/boot/boot.sdi \\\n                 newc:boot.wim:/sources/boot.wim\n    }\n\n");
            if (havePE)
                s.Append("    menuentry \"WinPE\" {\n        search --no-floppy --set=root --file /winpe/sources/boot.wim\n        linux16 /boot/wimboot\n        initrd16 newc:bootmgr:/winpe/bootmgr \\\n                 newc:bcd:/winpe/boot/bcd \\\n                 newc:boot.sdi:/winpe/boot/boot.sdi \\\n                 newc:boot.wim:/winpe/sources/boot.wim\n    }\nfi\n\n");
            else s.Append("fi\n\n");
            s.Append("if [ \"$grub_platform\" = \"efi\" ]; then\n    menuentry \"Windows (Setup" + (havePE ? " / WinPE" : "") + ")\" {\n        exit\n    }\nfi\n\n");
            s.Append("menuentry \"Reboot\" {\n    reboot\n}\nmenuentry \"Power off\" {\n    halt\n}\n");
            return s.ToString();
        }

        string Bcd(string store, string args, out int rc)
        {
            string o = Sys.Capture("bcdedit.exe", "/store " + Sys.Q(store) + " " + args, out rc);
            Log("    bcdedit " + args + (rc == 0 ? "" : "   -> FAILED"), rc == 0 ? Theme.Muted : Theme.Err);
            if (rc != 0) Log("    " + o.Trim(), Theme.Err);
            return o;
        }
        static string Guid(string o)
        {
            Match m = Regex.Match(o, @"\{[0-9a-fA-F\-]{36}\}");
            return m.Success ? m.Value : null;
        }

        void EditBcd(string bcd, IsoInfo bs, List<IsoInfo> winIsos, bool havePE)
        {
            Exec("attrib.exe", "-r -s -h " + Sys.Q(bcd), null);
            string orig = bcd + ".orig";
            if (!File.Exists(orig)) File.Copy(bcd, orig);
            File.Copy(orig, bcd, true);
            int rc;
            string vers = string.Join(", ", winIsos.Select(i => i.Product.Replace("Windows ", "")).Distinct().ToArray());
            Bcd(bcd, "/set {default} description " + Sys.Q("Windows Setup - " + vers), out rc); Need(rc == 0, "bcdedit failed.");
            string order = "{default}";
            if (havePE)
            {
                string o = Bcd(bcd, "/create /d \"WinPE ramdisk options\" /device", out rc); string rd = Guid(o); Need(rc == 0 && rd != null, "bcdedit could not create the ramdisk entry.");
                Bcd(bcd, "/set " + rd + " ramdisksdidevice boot", out rc); Need(rc == 0, "bcdedit failed.");
                Bcd(bcd, "/set " + rd + " ramdisksdipath \\winpe\\boot\\boot.sdi", out rc); Need(rc == 0, "bcdedit failed.");
                o = Bcd(bcd, "/copy {default} /d \"WinPE\"", out rc); string pe = Guid(o); Need(rc == 0 && pe != null, "bcdedit could not copy the Setup entry.");
                Bcd(bcd, "/set " + pe + " device ramdisk=[boot]\\winpe\\sources\\boot.wim," + rd, out rc); Need(rc == 0, "bcdedit failed.");
                Bcd(bcd, "/set " + pe + " osdevice ramdisk=[boot]\\winpe\\sources\\boot.wim," + rd, out rc); Need(rc == 0, "bcdedit failed.");
                order += " " + pe;
            }
            Bcd(bcd, "/displayorder " + order, out rc); Need(rc == 0, "bcdedit failed.");
            Bcd(bcd, "/set {bootmgr} displaybootmenu yes", out rc); Need(rc == 0, "bcdedit failed.");
        }

        // ---------- burn
        void Burn()
        {
            if (lastIso == null || !File.Exists(lastIso)) return;
            if (cmbDrive.SelectedItem == null) { MessageBox.Show(this, "No optical drive found.", "BootDisk Builder"); return; }
            string drv = cmbDrive.SelectedItem.ToString();
            if (new FileInfo(lastIso).Length > Limit &&
                MessageBox.Show(this, "The ISO is larger than the selected disc type. Burn anyway?", "BootDisk Builder", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            Log("Opening Windows Disc Image Burner for " + drv + " \u2026 tick \"Verify disc after burning\" and click Burn.", Theme.Accent);
            try { Process.Start("isoburn.exe", drv + " " + Sys.Q(lastIso)); }
            catch (Exception e) { Log("Could not start isoburn.exe: " + e.Message, Theme.Err); }
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--apply-update")
            {
                UpdateManager.ApplyUpdate(args);
                return;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            string scriptsDirectory;
            try { scriptsDirectory = BundledBuilderScript.Extract(); }
            catch (Exception e)
            {
                MessageBox.Show("Could not prepare the bundled ISO builder script:\r\n" + e.Message,
                    "BootDisk Builder", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            Application.Run(new MainForm(scriptsDirectory));
        }
    }
}
