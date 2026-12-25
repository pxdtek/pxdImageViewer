using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace pxdImageViewer.App;

/// <summary>What only the standalone app remembers: recent folders and which first-use tips were seen.</summary>
public sealed class AppState
{
    public List<string> RecentFolders { get; set; } = new();
    public bool HintSeen { get; set; }
    public bool DefaultAppDismissed { get; set; }

    private static string FilePath => Path.Combine(Path.GetDirectoryName(ViewerSettings.FilePath)!, "app.json");

    public static AppState Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize(File.ReadAllText(FilePath), AppStateJson.Default.AppState) ?? new();
        }
        catch
        {
            /* defaults */
        }

        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, AppStateJson.Default.AppState));
        }
        catch
        {
            /* best effort */
        }
    }
}

[JsonSerializable(typeof(AppState))]
internal sealed partial class AppStateJson : JsonSerializerContext;

/// <summary>
/// The standalone app's first minute: recent folders and "Open Pictures" on the empty screen, a one-time "make it your
/// photo viewer" (Store build only, where Windows knows it can open pictures), and a tips card the first time an image
/// is open (shown again with ?).
/// </summary>
public sealed class FirstUse
{
    private readonly ViewerWindow _w;
    private readonly AppState _s = AppState.Load();
    private Border? _hint;

    private ViewerControl V => _w.Viewer;

    public FirstUse(ViewerWindow w)
    {
        _w = w;
        BuildEmpty();
        V.CurrentChanged += OnCurrent;
        w.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.OemQuestion || (e.Key == Key.F1))
            {
                ShowHint(stay: true);
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
    }

    // ── empty screen ──────────────────────────────────────────────────────────────────────────────────────────────────

    private void BuildEmpty()
    {
        var x = V.EmptyExtras;
        x.Children.Clear();
        x.Margin = new Thickness(0, 14, 0, 0);
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        if (Directory.Exists(pictures))
            row.Children.Add(Pill("Open Pictures", () => V.Open(pictures)));
        x.Children.Add(row);

        var recents = _s.RecentFolders.Where(Directory.Exists).Take(5).ToList();
        if (recents.Count > 0)
        {
            x.Children.Add(new TextBlock { Text = "RECENT FOLDERS", Foreground = ViewerTheme.Muted, FontSize = 11, FontWeight = FontWeight.SemiBold, LetterSpacing = 0.8, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0) });
            foreach (var f in recents)
            {
                var folder = f;
                var item = new Border
                {
                    Background = Brushes.Transparent, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 6), MinWidth = 340, Cursor = new Cursor(StandardCursorType.Hand),
                    Child = new StackPanel
                    {
                        Children =
                        {
                            new TextBlock { Text = Path.GetFileName(folder.TrimEnd('\\', '/')) is { Length: > 0 } n ? n : folder, Foreground = ViewerTheme.Text, FontWeight = FontWeight.SemiBold, FontSize = 13 },
                            new TextBlock { Text = folder, Foreground = ViewerTheme.Muted, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 420 },
                        },
                    },
                };
                item.PointerEntered += (_, _) => item.Background = ViewerTheme.Hover;
                item.PointerExited += (_, _) => item.Background = Brushes.Transparent;
                item.PointerReleased += (_, e) =>
                {
                    e.Handled = true;
                    V.Open(folder);
                };
                x.Children.Add(item);
            }
        }

        // Windows lets only the user choose the default app; this just opens the right page (Store build: the package
        // tells Windows which picture types it opens, so it is listed there).
        if (Packaged.IsPackaged && !_s.DefaultAppDismissed)
        {
            var card = new Border
            {
                Background = ViewerTheme.AccentSoft, BorderBrush = ViewerTheme.PillBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 10), Margin = new Thickness(0, 16, 0, 0), MaxWidth = 460,
            };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
            buttons.Children.Add(Pill("Make it my photo viewer", () =>
            {
                Open("ms-settings:defaultapps");
                Dismiss();
            }));
            buttons.Children.Add(Pill("Not now", Dismiss, primary: false));
            card.Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "Open photos in pxd Image Viewer by double-clicking them?", Foreground = ViewerTheme.Text, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
                    new TextBlock { Text = "Windows' Default apps page opens: pick pxd Image Viewer there for the picture types you want.", Foreground = ViewerTheme.Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
                    buttons,
                },
            };
            x.Children.Add(card);

            void Dismiss()
            {
                _s.DefaultAppDismissed = true;
                _s.Save();
                card.IsVisible = false;
            }
        }
    }

    private void OnCurrent(string? path)
    {
        if (path is null)
            return;
        if (Path.GetDirectoryName(path) is { } dir)
        {
            _s.RecentFolders.RemoveAll(f => string.Equals(f, dir, StringComparison.OrdinalIgnoreCase));
            _s.RecentFolders.Insert(0, dir);
            if (_s.RecentFolders.Count > 8)
                _s.RecentFolders.RemoveRange(8, _s.RecentFolders.Count - 8);
            _s.Save();
        }

        if (!_s.HintSeen)
        {
            _s.HintSeen = true;
            _s.Save();
            ShowHint(stay: false);
        }
    }

    // ── tips ──────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The tips card above the toolbar; fades after a few seconds (unless asked for with ?, then a click hides it).</summary>
    public void ShowHint(bool stay)
    {
        if (_hint is null)
        {
            var keys = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto"), ColumnSpacing = 18, RowSpacing = 6 };
            (string Key, string What)[] tips = [("Wheel", "zoom"), ("← →", "next / previous"), ("Space", "slideshow"), ("F", "full screen"), ("Drag", "move around"), ("Double-click", "fit ↔ 100%"), ("I", "details"), ("?", "these tips")];
            for (var i = 0; i < tips.Length; i++)
            {
                var t = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 6,
                    Children =
                    {
                        new Border { Background = ViewerTheme.Hover, CornerRadius = new CornerRadius(5), Padding = new Thickness(7, 2), Child = new TextBlock { Text = tips[i].Key, Foreground = ViewerTheme.Text, FontWeight = FontWeight.SemiBold, FontSize = 12 } },
                        new TextBlock { Text = tips[i].What, Foreground = ViewerTheme.Muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                    },
                };
                Grid.SetColumn(t, i % 4);
                Grid.SetRow(t, i / 4);
                keys.Children.Add(t);
            }

            _hint = new Border
            {
                Background = ViewerTheme.Pill, BorderBrush = ViewerTheme.PillBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
                Padding = new Thickness(16, 12), Margin = new Thickness(12, 0, 12, 78), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
                Child = keys,
                Transitions = [new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(400) }],
            };
            _hint.PointerReleased += (_, _) => HideHint();
            V.Area.Children.Add(_hint);
        }

        _hint.IsVisible = true;
        _hint.Opacity = 1;
        if (!stay)
            DispatcherTimer.RunOnce(HideHint, TimeSpan.FromSeconds(7));
    }

    private void HideHint()
    {
        if (_hint is null)
            return;
        _hint.Opacity = 0;
        DispatcherTimer.RunOnce(() =>
        {
            if (_hint.Opacity == 0)
                _hint.IsVisible = false;
        }, TimeSpan.FromMilliseconds(450));
    }

    // ── helpers ───────────────────────────────────────────────────────────────────────────────────────────────────────

    internal static Border Pill(string text, Action click, bool primary = true)
    {
        var b = new Border
        {
            Child = new TextBlock { Text = text, Foreground = primary ? ViewerTheme.Back : ViewerTheme.Text, FontWeight = FontWeight.SemiBold, FontSize = 13 },
            Background = primary ? ViewerTheme.Accent : ViewerTheme.Hover,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 7),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        b.PointerReleased += (_, e) =>
        {
            e.Handled = true;
            click();
        };
        return b;
    }

    private static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); }
        catch { /* nothing to open it with */ }
    }
}
