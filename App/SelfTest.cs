using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Media.Imaging;

namespace pxdImageViewer.App;

/// <summary>
/// Exercises a build (especially the native AOT one, where trimming can break things the normal build never shows)
/// without opening a window: decode, folder listing, settings round-trip and an off-screen render of the viewer.
/// </summary>
internal static class SelfTest
{
    public static string Run(string image)
    {
        var sb = new StringBuilder();
        var fails = 0;
        void Check(bool ok, string what)
        {
            sb.AppendLine((ok ? "PASS " : "FAIL ") + what);
            if (!ok) fails++;
        }
        sb.AppendLine($"started {(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds:0} ms after launch");
        // Never read or move the real settings folder from a test.
        var testData = Path.Combine(Path.GetTempPath(), "pxdImageViewer-selftest");
        try { if (Directory.Exists(testData)) Directory.Delete(testData, true); } catch { }
        Environment.SetEnvironmentVariable("PXDVIEW_DATA", testData);
        try
        {
            var sw = Stopwatch.StartNew();
            using var img = ImageLoader.Load(image);
            Check(img.Width > 0, $"decoded {Path.GetFileName(image)}: {img.Width}×{img.Height} {img.Format} in {sw.ElapsedMilliseconds} ms");

            var exif = Exif.Read(SampleExifJpeg());
            string? Field(string name) => exif.FirstOrDefault(f => f.Name == name)?.Value;
            Check(Field("Camera make") == "pxd" && Field("Exposure time") == "1/250 s" && Field("F-number") == "f/2.8" &&
                  Field("ISO") == "400" && Field("Latitude")?.EndsWith("N  (51.5)") == true,
                $"EXIF read from a JPEG: {string.Join("; ", exif.Select(f => f.Name + " = " + f.Value))}");
            Check(Exif.Read(SampleExifJpeg()[..30]).Count == 0 && Exif.Read([]).Count == 0, "EXIF: cut-off or empty data gives no fields, no crash");

            var (files, index) = ImageFolder.Around(image);
            Check(index >= 0 && files.Count > 0, $"folder has {files.Count} images, this is #{index + 1}");

            var dir = Path.Combine(Path.GetTempPath(), "pxdImageViewer-selftest");
            ViewerSettings.FilePath = Path.Combine(dir, "settings.json");
            ViewerSettings.Load();
            ViewerSettings.Current.SlideSeconds = 7;
            ViewerSettings.Current.KeepZoom = true;
            ViewerSettings.SaveNow();
            ViewerSettings.Load();
            Check(ViewerSettings.Current.SlideSeconds == 7 && ViewerSettings.Current.KeepZoom, "settings save and load");

            // Settings folder from before the pxd rename: moved once, then left alone.
            var oldDir = Path.Combine(dir, ViewerMigration.FormerName(ViewerMigration.AppId));
            var newDir = Path.Combine(dir, ViewerMigration.AppId);
            Directory.CreateDirectory(oldDir);
            File.WriteAllText(Path.Combine(oldDir, "settings.json"), "{\"SlideSeconds\": 9}");
            var moved = ViewerMigration.Folder(oldDir, newDir);
            Check(moved && !Directory.Exists(oldDir) && File.Exists(Path.Combine(newDir, "settings.json")), "migration: old settings folder moved to the new name");
            Directory.CreateDirectory(oldDir);
            var again = ViewerMigration.Folder(oldDir, newDir);
            Check(!again && Directory.Exists(oldDir) && File.ReadAllText(Path.Combine(newDir, "settings.json")).Contains('9'), "migration: second run is a no-op");
            Check(!ViewerMigration.Folder(Path.Combine(dir, "missing"), Path.Combine(dir, "x")), "migration: nothing to move is a no-op");

            Check(PinchTest.Run(img), "trackpad pinch follows pointer and reverses immediately");
            var viewer = new ViewerControl();
            viewer.Measure(new Size(1000, 700));
            viewer.Arrange(new Rect(0, 0, 1000, 700));
            viewer.Canvas.Show(img);
            viewer.Canvas.SetZoom(8);
            viewer.Measure(new Size(1000, 700));
            viewer.Arrange(new Rect(0, 0, 1000, 700));
            using var rtb = new RenderTargetBitmap(new PixelSize(1000, 700));
            rtb.Render(viewer);
            var png = Path.Combine(dir, "render.png");
            rtb.Save(png);
            Check(new FileInfo(png).Length > 1000, $"viewer renders off-screen at 800% ({png})");
            viewer.Canvas.Show(null);

            // Send feedback (rule 7): the shared window draws, and a ticket goes to a stand-in desk on this computer.
            pxdStandard.pxdChrome.Configure("pxdImageViewer", dir);
            var feedback = Feedback.SelfTest(dir);
            Check(feedback.Ok, "send feedback: " + feedback.Detail);

            // Opening a list at an image shows that image, not the first (with shuffle off and on).
            var list = new List<string> { "a.png", "b.png", "c.png", "d.png" }.Select(n => Path.Combine(dir, n)).ToList();
            foreach (var shuffle in new[] { false, true })
            {
                ViewerSettings.Current.Shuffle = shuffle;
                var v = new ViewerControl();
                v.Open(list, 2);
                Check(v.CurrentPath == list[2], $"open at the clicked image, shuffle {(shuffle ? "on" : "off")} (got {Path.GetFileName(v.CurrentPath)})");
                v.Open(list, 0);
                Check(v.CurrentPath == list[0], $"reopen at another image, shuffle {(shuffle ? "on" : "off")}");
            }
            ViewerSettings.Current.Shuffle = false;

            // Off the UI thread: pxdUpdate awaits without ConfigureAwait, and the Avalonia context here is never pumped.
            Task.Run(() => UpdateChecks(Path.Combine(dir, "update"), Check)).Wait();
            Directory.Delete(dir, true);
        }
        catch (Exception ex)
        {
            Check(false, "crashed: " + ex);
        }
        sb.AppendLine(fails == 0 ? "ALL PASSED" : $"{fails} FAILED");
        return sb.ToString();
    }

    /// <summary>A tiny JPEG header with an EXIF block (little-endian): make, exposure, f-number, ISO and GPS latitude.</summary>
    private static byte[] SampleExifJpeg()
    {
        var t = new List<byte>();
        void U16(int v) { t.Add((byte)v); t.Add((byte)(v >> 8)); }
        void U32(long v) { U16((int)(v & 0xFFFF)); U16((int)(v >> 16)); }
        void Entry(int tag, int type, int count, long value) { U16(tag); U16(type); U32(count); U32(value); }
        // Header, then IFD0 at 8: Make ("pxd" inline), Exif pointer, GPS pointer.
        t.AddRange("II*\0"u8.ToArray()); U32(8);
        U16(3); Entry(0x010F, 2, 4, 0x00647870); Entry(0x8769, 4, 1, 50); Entry(0x8825, 4, 1, 104); U32(0);
        // Exif IFD at 50: exposure time and f-number (rationals at 160 and 168), ISO (inline).
        U16(3); Entry(0x829A, 5, 1, 160); Entry(0x829D, 5, 1, 168); Entry(0x8827, 3, 1, 400); U32(0);
        while (t.Count < 104) t.Add(0);
        // GPS IFD at 104: latitude ref "N", latitude (3 rationals at 176).
        U16(2); Entry(1, 2, 2, 'N'); Entry(2, 5, 3, 176); U32(0);
        while (t.Count < 160) t.Add(0);
        U32(1); U32(250); U32(28); U32(10);              // 160: 1/250, 168: 28/10
        U32(51); U32(1); U32(30); U32(1); U32(0); U32(1); // 176: 51° 30′ 0″
        var app1 = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE1, (byte)((t.Count + 8) >> 8), (byte)(t.Count + 8) };
        app1.AddRange("Exif\0\0"u8.ToArray());
        app1.AddRange(t);
        app1.AddRange(new byte[] { 0xFF, 0xD9 });
        return app1.ToArray();
    }

    /// <summary>
    /// Update before start (pxdUpdate): never for --self-test, and a fake release on a local HttpListener: found,
    /// a bad checksum changes nothing, the files in a temp app folder are swapped. Nothing real is updated or started.
    /// </summary>
    private static void UpdateChecks(string root, Action<bool, string> check)
    {
        check(!pxdStandard.pxdUpdate.BeforeStart(Program.Repo, Program.AssetPattern, ["--self-test"]), "update before start: never during --self-test");
        check(Regex.IsMatch("pxdImageViewer-1.1.1-win-x64.zip", Program.AssetPattern) && !Regex.IsMatch("pxdImageViewer-1.1.1-win-x64.zip.sha256", Program.AssetPattern),
            "update asset pattern matches the release zip only");

        var app = Path.Combine(root, "app");
        var pkg = Path.Combine(root, "pkg");
        Directory.CreateDirectory(app);
        Directory.CreateDirectory(pkg);
        File.WriteAllText(Path.Combine(app, "pxdImageViewer.exe"), "old exe");
        File.WriteAllText(Path.Combine(app, "libSkiaSharp.dll"), "old lib");
        File.WriteAllText(Path.Combine(pkg, "pxdImageViewer.exe"), "new exe");
        File.WriteAllText(Path.Combine(pkg, "libSkiaSharp.dll"), "new lib");
        var zip = Path.Combine(root, "pxdImageViewer-9.9.9-win-x64.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(pkg, zip);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(zip))).ToLowerInvariant();

        Environment.SetEnvironmentVariable("PXD_UPDATE_API", null);
        check(pxdStandard.pxdUpdate.ApiBases().SequenceEqual(["https://pxdtek.com/gh", "https://api.github.com"]), "update: release info from pxdtek.com first, GitHub as the fallback");
        check(pxdStandard.pxdUpdate.GitHubCopy("https://pxdtek.com/dl/pxdImageViewer/v1.1.2/pxdImageViewer-1.1.2-win-x64.zip") ==
              "https://github.com/pxdtek/pxdImageViewer/releases/download/v1.1.2/pxdImageViewer-1.1.2-win-x64.zip", "update: a pxdtek.com download falls back to the same file on GitHub");

        var badSum = false;
        var blocked = false;
        var prefix = $"http://127.0.0.1:{new Random().Next(41000, 49000)}/";
        using var listener = new System.Net.HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        var serving = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                System.Net.HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch { return; }
                if (blocked && ctx.Request.Url!.AbsolutePath is "/repos/pxdtek/pxdImageViewer/releases/latest" or "/zip")
                {
                    // What a web filter answers instead of the real thing.
                    ctx.Response.ContentType = "text/html; charset=utf-8";
                    try { await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("<!DOCTYPE html><html><body>Blocked by your network.</body></html>")); } catch { }
                    ctx.Response.Close();
                    continue;
                }
                byte[] body = ctx.Request.Url!.AbsolutePath switch
                {
                    "/repos/pxdtek/pxdImageViewer/releases/latest" => Encoding.UTF8.GetBytes(
                        $"{{\"tag_name\":\"v9.9.9\",\"assets\":[{{\"name\":\"pxdImageViewer-9.9.9-win-x64.zip\",\"browser_download_url\":\"{prefix}zip\"}}," +
                        $"{{\"name\":\"pxdImageViewer-9.9.9-win-x64.zip.sha256\",\"browser_download_url\":\"{prefix}sum\"}}]}}"),
                    "/zip" => File.ReadAllBytes(zip),
                    "/sum" => Encoding.ASCII.GetBytes((badSum ? new string('0', 64) : hash) + "  pxdImageViewer-9.9.9-win-x64.zip"),
                    _ => [],
                };
                ctx.Response.StatusCode = body.Length == 0 ? 404 : 200;
                try { await ctx.Response.OutputStream.WriteAsync(body); } catch { }
                ctx.Response.Close();
            }
        });

        Environment.SetEnvironmentVariable("PXD_UPDATE_API", prefix.TrimEnd('/'));
        try
        {
            var plan = pxdStandard.pxdUpdate.FindUpdateAsync(Program.Repo, Program.AssetPattern, new Version(1, 1, 1)).GetAwaiter().GetResult();
            check(plan is { Sum: not null }, "update: newer release found (with checksum)");
            check(pxdStandard.pxdUpdate.FindUpdateAsync(Program.Repo, Program.AssetPattern, new Version(9, 9, 9)).GetAwaiter().GetResult() is null, "update: current copy left alone");
            var exe = Path.Combine(app, "pxdImageViewer.exe");
            blocked = true;
            check(pxdStandard.pxdUpdate.FindUpdateAsync(Program.Repo, Program.AssetPattern, new Version(1, 1, 1)).GetAwaiter().GetResult() is null,
                "update: a block page is never read as release info");
            var notApplied = !pxdStandard.pxdUpdate.ApplyAsync(plan!.Value.Zip, plan.Value.Sum, app, exe, [], start: false).GetAwaiter().GetResult();
            check(notApplied && File.ReadAllText(exe) == "old exe" && Directory.GetFiles(app, "*.pxdold").Length == 0, "update: a block page instead of the zip changes nothing");
            blocked = false;
            badSum = true;
            var refused = !pxdStandard.pxdUpdate.ApplyAsync(plan!.Value.Zip, plan.Value.Sum, app, exe, [], start: false).GetAwaiter().GetResult();
            check(refused && File.ReadAllText(exe) == "old exe", "update: a bad checksum changes nothing");
            badSum = false;
            var ok = pxdStandard.pxdUpdate.ApplyAsync(plan.Value.Zip, plan.Value.Sum, app, exe, [], start: false).GetAwaiter().GetResult();
            check(ok && File.ReadAllText(exe) == "new exe" && File.ReadAllText(Path.Combine(app, "libSkiaSharp.dll")) == "new lib", "update: exe and native libs swapped");
            pxdStandard.pxdUpdate.CleanUp(app);
            check(Directory.GetFiles(app, "*.pxdold").Length == 0, "update: set-aside files removed at next start");
            check(pxdStandard.pxdUpdate.ThisVersion() >= new Version(1, 1, 1), $"update: this copy reads its own version ({pxdStandard.pxdUpdate.ThisVersion()})");
        }
        catch (Exception ex)
        {
            check(false, "update checks crashed: " + ex.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PXD_UPDATE_API", null);
            listener.Stop();
            serving.Wait(2000);
        }
    }
}
