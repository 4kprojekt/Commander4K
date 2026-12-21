using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Declarative;
using Avalonia.Media;
using Avalonia.Threading;
using Commander4K.App.Composition;
using Commander4K.App.Panels;
using Commander4K.App.Preview;
using Commander4K.App.Splash;
using Commander4K.App.Theming;
using Commander4K.Core.Configuration;
using Commander4K.Core.Input;
using Commander4K.Core.Localization;
using Commander4K.Core.Updates;

namespace Commander4K.App.Dialogs;

/// <summary>
/// One searchable page for everything configurable: settings, key bindings and the raw JSON files. Changes are
/// saved immediately; JSON stays the source of truth, so hand edits keep working. It is the view of the
/// <c>config/</c> folder and opens as a panel tab there; the Pliki/Podgląd switch shows the files themselves.
/// </summary>
public sealed class SettingsView : FolderModeView
{
    private static string KeysCategory => Loc.T("Skróty klawiszowe");
    private static string FilesCategory => Loc.T("Pliki konfiguracyjne");

    private readonly AppHost _host;
    private readonly Action<string> _onChanged;
    private readonly Action<string> _openInPanel;
    private readonly Func<Task> _checkForUpdates;
    private readonly Action _openMcpConnect;
    private TextBox _search = null!;
    private StackPanel _content = null!;
    private StackPanel _nav = null!;
    private TextBlock _keyStatus = null!;

    public SettingsView(AppHost host, SkinBrushes brushes, Action<string> onChanged, Func<Task> checkForUpdates, Action<string> openInPanel, Action openMcpConnect, string? query = null)
        : base(brushes)
    {
        _host = host;
        _openMcpConnect = openMcpConnect;
        _onChanged = onChanged;
        _openInPanel = openInPanel;
        _checkForUpdates = checkForUpdates;
        _initialQuery = query;
        Build();
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(FocusSearch, DispatcherPriority.Loaded);
    }

    public override string Title => Loc.T("Ustawienia");

    /// <summary>Shows the settings matching <paramref name="query"/> (an already open tab reused for a new search).</summary>
    public void Search(string? query)
    {
        _search.Text = query ?? string.Empty;
        FocusSearch();
    }

    private void FocusSearch()
    {
        _search.Focus();
        _search.CaretIndex = _search.Text?.Length ?? 0;
    }

    private readonly string? _initialQuery;
    private ScrollViewer _scroll = null!;

    protected override Control BuildLayout()
    {
        var brushes = Brushes;
        var query = _search?.Text ?? _initialQuery;

        _search = new TextBox().Text(query ?? string.Empty)
            .PlaceholderText(Loc.T("Szukaj ustawień, skrótów, plików… (np. „ukryte”, „F5”, „aktualizacje”)"));
        var searchField = Ds.SearchField(brushes, _search).MaxWidth(560).MinWidth(420);
        _search.TextChanged += (_, _) => ScheduleRebuild();
        _content = new StackPanel().Spacing(22).Margin(24, 20, 24, 0);
        _loading = new WaveDots { Foreground = brushes.MutedForeground, DotSize = 6, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(24, 12, 24, 24) };
        _nav = new StackPanel().Spacing(2);
        _keyStatus = new TextBlock().TextWrapping(TextWrapping.Wrap).Foreground(brushes.Error).IsVisible(false).Margin(24, 10, 24, 0);

        // Design system: top bar (title + search), section list on the left, cards on the right, footer with actions.
        var top = new Border().BorderBrush(brushes.PanelBorder).BorderThickness(new Thickness(0, 0, 0, 1)).Padding(Ds.WindowHeaderPadding).Child(
            new Grid().Cols("Auto,*").Children(
                Ds.WindowTitle(brushes, Loc.T("Ustawienia")).Margin(0, 0, 24, 0).MinWidth(160),
                searchField.Col(1).HorizontalAlignment(HorizontalAlignment.Left)));
        var version = new TextBlock().Text(Loc.T("Wersja {0} · zmiany zapisywane od razu w config/settings.json", AppVersion.Display)).FontSize(11)
            .Foreground(brushes.MutedForeground).TextWrapping(TextWrapping.Wrap).Margin(10, 8, 10, 0);
        DockPanel.SetDock(version, Dock.Bottom);
        var nav = new Border().Width(230).Background(brushes.HeaderBackground).BorderBrush(brushes.PanelBorder)
            .BorderThickness(new Thickness(0, 0, 1, 0)).Padding(10, 12).Child(new DockPanel().Children(
                version,
                new ScrollViewer().Content(_nav)));
        var footer = Ds.Footer(brushes,
            new TextBlock().Text(Loc.T("Esc czyści wyszukiwanie, drugie Esc pokazuje pliki folderu config · Tab przechodzi między kontrolkami")).FontSize(12)
                .Foreground(brushes.MutedForeground).TextTrimming(TextTrimming.CharacterEllipsis),
            Ds.Button(brushes, Loc.T("Sprawdź aktualizacje"), () => _ = _checkForUpdates()),
            Ds.Button(brushes, Loc.T("O programie"), () =>
            {
                if (OwnerWindow is { } owner)
                {
                    _ = new AboutDialog(brushes).ShowAsync(owner);
                }
            }),
            Ds.Button(brushes, Loc.T("Pokaż pliki"), RequestClose, ButtonKind.Primary));
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        DockPanel.SetDock(nav, Dock.Left);
        DockPanel.SetDock(_keyStatus, Dock.Top);
        var content = new DockPanel().Children(top, footer, nav, _keyStatus, _scroll = Scroll(new StackPanel().Children(_content, _loading)));
        _scroll.ScrollChanged += (_, _) => FollowScroll();
        Rebuild();
        return content;
    }

    public override bool HandleKey(KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return false;
        }

        if (_cancelBindingEdit is { } cancel)
        {
            cancel();
            return true;
        }

        if (!string.IsNullOrEmpty(_search.Text))
        {
            _search.Text = string.Empty;
        }
        else
        {
            RequestClose();
        }

        return true;
    }

    public override void AppendText(string text)
    {
        _search.Text += text;
        FocusSearch();
    }

    private WaveDots _loading = null!;
    private IDisposable? _searchTimer;
    private int _generation;
    private Action? _cancelBindingEdit;

    /// <summary>Typing in the search box rebuilds the page 150 ms after the last key, not on every key.</summary>
    private void ScheduleRebuild()
    {
        _searchTimer?.Dispose();
        _searchTimer = DispatcherTimer.RunOnce(Rebuild, TimeSpan.FromMilliseconds(150));
    }

    private sealed record SettingPlan(SettingDescriptor Setting, IReadOnlyList<SettingChoice>? Choices);

    private sealed record CommandPlan(string Id, string Description, string Bindings);

    private sealed record PagePlan(
        IReadOnlyList<IGrouping<string, SettingPlan>> Settings, IReadOnlyList<CommandPlan> Commands, bool ShowFiles, Dictionary<string, string> Bindings);

    /// <summary>
    /// Everything that is not a control is worked out on the thread pool (search, the key bindings, the language list
    /// read from <c>config/i18n</c>); the UI thread only adds controls, a few rows per dispatcher turn, with the wave
    /// dots below until the last row is in.
    /// </summary>
    private void Rebuild()
    {
        _searchTimer?.Dispose();
        _searchTimer = null;
        var generation = ++_generation;
        var query = _search.Text;
        _content.Children.Clear();
        _nav.Children.Clear();
        _navItems.Clear();
        _activeNav = null;
        _cancelBindingEdit = null;
        _loading.IsVisible = true;
        _ = BuildPageAsync(generation, query);
    }

    private async Task BuildPageAsync(int generation, string? query)
    {
        PagePlan plan;
        try
        {
            plan = await Task.Run(() => Plan(query));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (generation == _generation)
            {
                _loading.IsVisible = false;
                _content.Children.Add(Ds.Notice(Brushes, ex.Message, NoticeKind.Error));
            }

            return;
        }

        if (generation != _generation)
        {
            return;
        }

        var rows = new List<(StackPanel Card, Func<Control> Create)>();
        foreach (var group in plan.Settings)
        {
            var card = Section(group.Key);
            rows.AddRange(group.Select(item => (card, (Func<Control>)(() => Row(item.Setting.Title,
                item.Setting.Description + (item.Setting.RequiresRestart ? Loc.T(" (wymaga ponownego uruchomienia)") : ""), Editor(item))))));
        }

        if (plan.Commands.Count > 0)
        {
            var card = Section(KeysCategory, Loc.T("Kilka skrótów oddziel średnikiem, akord spacją (np. „F5; Ctrl+K Ctrl+C”). Pusty = brak skrótu."));
            rows.AddRange(plan.Commands.Select(command => (card, (Func<Control>)(() => Row(command.Description, command.Id, BindingEditor(command.Id, command.Bindings))))));
        }

        if (plan.ShowFiles)
        {
            var card = Section(FilesCategory);
            rows.Add((card, () => new Border().Padding(16, 12).Child(new WrapPanel().Children(
                FileButton(Loc.T("📂 Folder konfiguracji"), () => DesktopShell.OpenFolder(_host.Config.ConfigDirectory)),
                FileButton("⌨ keymap.json", () => _ = _host.Tools.EditAsync(_host.Config.KeymapPath)),
                FileButton(Loc.T("🛠 tools.json (edytor, diff, terminal)"), () => _ = _host.Tools.EditAsync(_host.Config.ToolsPath)),
                FileButton(Loc.T("🎨 Folder skórek"), () => DesktopShell.OpenFolder(_host.Config.SkinsDirectory))))));
        }

        if (_content.Children.Count == 0)
        {
            _content.Children.Add(new TextBlock().Text(Loc.T("Nic nie pasuje do wyszukiwania.")).Foreground(Brushes.MutedForeground).Margin(0, 20));
        }

        // A dozen rows per turn at background priority: keys, scrolling and the dots keep running between batches.
        const int Batch = 12;
        for (var i = 0; i < rows.Count; i++)
        {
            if (i > 0 && i % Batch == 0)
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                if (generation != _generation)
                {
                    return;
                }
            }

            var (card, create) = rows[i];
            var row = create();
            if (card.Children.Count > 0 && row is Border border)
            {
                border.BorderBrush = Brushes.PanelBorder;
                border.BorderThickness = new Thickness(0, 1, 0, 0);
            }

            card.Children.Add(row);
        }

        _loading.IsVisible = false;
    }

    private PagePlan Plan(string? query)
    {
        var bindings = _host.KeyBindings
            .GroupBy(b => b.Value, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => string.Join("; ", g.Select(b => b.Key)), StringComparer.OrdinalIgnoreCase);
        var settings = SettingsCatalog.Search(_host.SettingsCatalog, query)
            .Select(s => new SettingPlan(s, s.Kind == SettingKind.Choice ? s.Choices?.Invoke() ?? [] : null))
            .GroupBy(p => p.Setting.Category)
            .ToList();
        var commands = SettingsCatalog.Search(
                _host.ListCommands().OrderBy(c => c.Description, StringComparer.CurrentCulture).ToList(),
                query,
                c => c.Description,
                c => [KeysCategory, Loc.T("skrót klawisz"), c.Id, bindings.GetValueOrDefault(c.Id) ?? string.Empty])
            .Select(c => new CommandPlan(c.Id, c.Description, bindings.GetValueOrDefault(c.Id) ?? string.Empty))
            .ToList();
        var showFiles = SettingsCatalog.Search([FilesCategory], query, s => s, _ => ["json", "folder", "konfiguracja", "keymap", "tools", Loc.T("narzędzia"), Loc.T("skórki"), "plik"]).Count > 0;
        return new PagePlan(settings, commands, showFiles, bindings);
    }

    /// <summary>
    /// One section: an 11 px uppercase accent heading and a card (6 px corners) whose rows, added later, are separated
    /// by rules; plus an entry in the section list on the left that scrolls to it. Returns the card.
    /// </summary>
    private StackPanel Section(string title, string? note = null)
    {
        var card = new StackPanel();
        var heading = Ds.SectionHeading(Brushes, title)
            .Margin(0, 0, 0, 8);
        var section = new StackPanel().Children(heading);
        if (note is not null)
        {
            section.Children.Add(Ds.Muted(Brushes, note).Margin(0, 0, 0, 8));
        }

        section.Children.Add(Ds.Box(Brushes, card, new Thickness(0)).ClipToBounds(true));
        _content.Children.Add(section);

        // Design: 32 px items; the active one on hoverBackground, semibold, with a 3 px accent bar on its left edge.
        var bar = new Border().Width(3).Height(16).CornerRadius(new CornerRadius(2)).Background(Brushes.Accent)
            .HorizontalAlignment(HorizontalAlignment.Left).VerticalAlignment(VerticalAlignment.Center).IsVisible(false);
        var label = new TextBlock().Text(title).TextTrimming(TextTrimming.CharacterEllipsis).VerticalAlignment(VerticalAlignment.Center).Margin(10, 0, 0, 0);
        var navButton = new Button().Height(32).Padding(0).HorizontalAlignment(HorizontalAlignment.Stretch)
            .HorizontalContentAlignment(HorizontalAlignment.Stretch).VerticalContentAlignment(VerticalAlignment.Stretch)
            .Background(Avalonia.Media.Brushes.Transparent).BorderThickness(new Thickness(0)).CornerRadius(new CornerRadius(Brushes.ControlRadius))
            .Foreground(Brushes.WindowForeground).Content(new Panel().Children(bar, label));
        var item = new NavItem(navButton, bar, label, section);
        navButton.OnClick(_ =>
        {
            SetActive(item);
            ScrollToSection(section);
        });
        _navItems.Add(item);
        _nav.Children.Add(navButton);
        if (_navItems.Count == 1)
        {
            SetActive(item);
        }

        return card;
    }

    private sealed record NavItem(Button Button, Border Bar, TextBlock Label, Control Section);

    private readonly List<NavItem> _navItems = [];
    private NavItem? _activeNav;
    private bool _scrollingToSection;

    private void SetActive(NavItem item)
    {
        if (ReferenceEquals(_activeNav, item))
        {
            return;
        }

        foreach (var nav in _navItems)
        {
            var on = ReferenceEquals(nav, item);
            nav.Button.Background = on ? Brushes.HoverBackground : Avalonia.Media.Brushes.Transparent;
            nav.Button.Foreground = on ? Brushes.FileForeground : Brushes.WindowForeground;
            nav.Label.FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal;
            nav.Bar.IsVisible = on && Brushes.IsModern;
        }

        _activeNav = item;
    }

    /// <summary>While scrolling, the section list marks the last section whose heading has reached the top.</summary>
    private void FollowScroll()
    {
        if (_scrollingToSection || _navItems.Count == 0)
        {
            return;
        }

        var active = _navItems[0];
        foreach (var item in _navItems)
        {
            if (item.Section.TranslatePoint(default, _content) is { } origin && origin.Y - 24 <= _scroll.Offset.Y)
            {
                active = item;
            }
        }

        SetActive(active);
    }

    private void ScrollToSection(Control section)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (section.TranslatePoint(default, _content) is { } origin)
            {
                _scrollingToSection = true;
                _scroll.Offset = new Vector(_scroll.Offset.X, Math.Max(0, origin.Y - 16));
                Dispatcher.UIThread.Post(() => _scrollingToSection = false, DispatcherPriority.Background);
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Design system: min. 60 px, 10/16 px padding, semibold title, muted description, the control on the right.</summary>
    private Border Row(string title, string description, Control editor) =>
        new Border()
            .Padding(16, 10)
            .MinHeight(60)
            .Child(new Grid().Cols("*,Auto").Children(
                new StackPanel().VerticalAlignment(VerticalAlignment.Center).Children(
                    new TextBlock().Text(title).FontWeight(FontWeight.SemiBold).Foreground(Brushes.FileForeground).TextWrapping(TextWrapping.Wrap),
                    new TextBlock().Text(description).FontSize(12).Foreground(Brushes.MutedForeground).TextWrapping(TextWrapping.Wrap).Margin(0, 2, 0, 0)),
                editor.Col(1).Margin(16, 0, 0, 0).VerticalAlignment(VerticalAlignment.Center)));

    private Control Editor(SettingPlan plan)
    {
        var setting = plan.Setting;
        switch (setting.Kind)
        {
            case SettingKind.Toggle:
                var toggle = new ToggleSwitch().IsChecked((bool?)setting.Get(_host.Settings)).OnContent(Loc.T("Wł.")).OffContent(Loc.T("Wył."));
                toggle.IsCheckedChanged += (_, _) => Commit(setting, toggle.IsChecked == true);
                if (setting.Key == "mcp.enabled")
                {
                    // The connection instructions live in their own window; reachable here once the server is on.
                    return new StackPanel().Orientation(Orientation.Horizontal).Spacing(12).Children(
                        Ds.Button(Brushes, Loc.T("Instrukcje połączenia…"), _openMcpConnect).VerticalAlignment(VerticalAlignment.Center),
                        toggle);
                }

                return toggle;

            case SettingKind.Choice:
                var choices = plan.Choices ?? [];
                if (choices.Count is 2 or 3 && choices.All(c => c.Label.Length <= 14))
                {
                    // Few short choices: a segmented control, as in the design (Gęstość).
                    return Ds.Segmented(Brushes, [.. choices.Select(c => c.Label)],
                        choices.ToList().FindIndex(c => Equals(c.Value, setting.Get(_host.Settings))),
                        index => Commit(setting, choices[index].Value));
                }

                var combo = new ComboBox().Width(260).ItemsSource(choices.Select(c => c.Label).ToList());
                combo.SelectedIndex = choices.ToList().FindIndex(c => Equals(c.Value, setting.Get(_host.Settings)));
                combo.SelectionChanged += (_, _) =>
                {
                    if (combo.SelectedIndex >= 0)
                    {
                        Commit(setting, choices[combo.SelectedIndex].Value);
                    }
                };
                return combo;

            default:
                var text = new TextBox().Width(300).Text(setting.Get(_host.Settings) as string ?? string.Empty);
                text.LostFocus += (_, _) => Commit(setting, text.Text);
                text.KeyDown += (_, e) =>
                {
                    if (e.Key == Key.Enter)
                    {
                        Commit(setting, text.Text);
                        e.Handled = true;
                    }
                };
                if (setting.Key.Equals("pluginCatalogUrl", StringComparison.OrdinalIgnoreCase))
                {
                    var open = new Button().Width(34).Height(30).Content("↗")
                        .OnClick(async _ => await OpenCatalogUrlAsync(text.Text));
                    ToolTip.SetTip(open, Loc.T("Otwórz w przeglądarce systemowej"));
                    open.IsEnabled = Core.Web.WebUrl.IsWebUrl(text.Text);
                    text.TextChanged += (_, _) => open.IsEnabled = Core.Web.WebUrl.IsWebUrl(text.Text);
                    return new Grid().Cols("*,Auto").Children(text, open.Col(1).Margin(6, 0, 0, 0));
                }

                return text;
        }
    }

    private async Task OpenCatalogUrlAsync(string? url)
    {
        if (!Core.Web.WebUrl.IsWebUrl(url))
        {
            return;
        }

        if (OwnerWindow is not { } owner)
        {
            return;
        }

        var target = await new LinkOpenDialog(Brushes, url!).ShowAsync(owner);
        if (target == LinkOpenTarget.SystemBrowser)
        {
            AboutDialog.OpenUrl(url!);
        }
        else if (target == LinkOpenTarget.ActivePanel)
        {
            _openInPanel(url!);
        }
    }

    private void Commit(SettingDescriptor setting, object? value)
    {
        if (Equals(setting.Get(_host.Settings), value))
        {
            return;
        }

        setting.Set(_host.Settings, value);
        _ = ApplyAndSaveAsync(setting.Key);
    }

    /// <summary>Applying (logins are decrypted) and writing settings.json happen on the thread pool; then the window reacts.</summary>
    private async Task ApplyAndSaveAsync(string key)
    {
        var error = await Task.Run(async () =>
        {
            try
            {
                _host.ApplySettings();
                await _host.SaveSettingsAsync();
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                return ex.Message;
            }
        });
        _keyStatus.IsVisible = error is not null;
        _keyStatus.Foreground = Brushes.Error;
        _keyStatus.Text = error is null ? string.Empty : Loc.T("Nie zapisano ustawień: {0}", error);
        _onChanged(key);
    }

    private string BindingsText(string commandId) =>
        string.Join("; ", _host.KeyBindings.Where(b => string.Equals(b.Value, commandId, StringComparison.OrdinalIgnoreCase)).Select(b => b.Key));

    /// <summary>
    /// The shortcuts of a command as a flat button (hundreds of text boxes made the page slow to build); a click turns
    /// it into a text box, Enter or leaving it saves, Esc cancels.
    /// </summary>
    private Decorator BindingEditor(string commandId, string bindings)
    {
        var host = new Decorator();
        Button Display(string text)
        {
            var button = Ds.Button(Brushes, text.Length > 0 ? text : "—", Edit, ButtonKind.Toolbar);
            button.Width = 220;
            button.Height = 30;
            button.FontFamily = Brushes.MonospaceFamily;
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            ToolTip.SetTip(button, Loc.T("Kliknij, aby zmienić skróty"));
            return button;
        }

        void Edit()
        {
            var box = new TextBox().Width(220).Height(30).Text(BindingsText(commandId)).FontFamily(Brushes.MonospaceFamily);
            var done = false;
            void Finish()
            {
                done = true;
                _cancelBindingEdit = null;
                host.Child = Display(BindingsText(commandId));
            }

            async Task SaveAsync()
            {
                if (done)
                {
                    return;
                }

                await CommitBindingsAsync(commandId, box.Text);
                Finish();
            }

            box.LostFocus += async (_, _) => await SaveAsync();
            box.KeyDown += async (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    await SaveAsync();
                }
            };
            _cancelBindingEdit = Finish;
            host.Child = box;
            Dispatcher.UIThread.Post(() =>
            {
                box.Focus();
                box.SelectAll();
            }, DispatcherPriority.Loaded);
        }

        host.Child = Display(bindings);
        return host;
    }

    private async Task CommitBindingsAsync(string commandId, string? text)
    {
        var requested = (text ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        if (string.Join("; ", requested) == BindingsText(commandId))
        {
            return;
        }

        var bindings = _host.KeyBindings
            .Where(b => !string.Equals(b.Value, commandId, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(b => b.Key, b => b.Value, StringComparer.OrdinalIgnoreCase);
        var conflicts = new List<string>();
        try
        {
            foreach (var sequence in requested)
            {
                var canonical = string.Join(' ', sequence.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(s => KeyStroke.Parse(s).ToString()));
                foreach (var clash in bindings.Where(b => string.Equals(Canonical(b.Key), canonical, StringComparison.Ordinal)).ToList())
                {
                    conflicts.Add(Loc.T("{0} był przypisany do „{1}”", canonical, clash.Value));
                    bindings.Remove(clash.Key);
                }

                bindings[canonical] = commandId;
            }

            await Task.Run(() => _host.SaveKeyBindingsAsync(bindings));
            _keyStatus.IsVisible = conflicts.Count > 0;
            _keyStatus.Foreground = Brushes.SelectedForeground;
            _keyStatus.Text = conflicts.Count > 0 ? Loc.T("Przeniesiono skróty: ") + string.Join("; ", conflicts) + "." : string.Empty;
        }
        catch (FormatException ex)
        {
            _keyStatus.IsVisible = true;
            _keyStatus.Foreground = Brushes.Error;
            _keyStatus.Text = Loc.T("Niepoprawny skrót: {0}", ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _keyStatus.IsVisible = true;
            _keyStatus.Foreground = Brushes.Error;
            _keyStatus.Text = Loc.T("Nie zapisano ustawień: {0}", ex.Message);
        }
    }

    private static string Canonical(string sequence)
    {
        try
        {
            return string.Join(' ', sequence.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(s => KeyStroke.Parse(s).ToString()));
        }
        catch (FormatException)
        {
            return sequence;
        }
    }

    private static Button FileButton(string text, Action onClick) =>
        new Button().Content(text).Margin(0, 0, 8, 8).OnClick(_ => onClick());
}

public sealed class AboutDialog : DialogWindow<bool>
{
    public const string RepositoryUrl = "https://github.com/4kprojekt/Commander4K";

    /// <summary>The isometric design tool the start-up animation was drawn in.</summary>
    public const string IsoGlowUrl = "https://isoglow.dev/";

    public AboutDialog(SkinBrushes brushes) : base(Loc.T("O programie"), brushes, 520)
    {
        HeaderGlyph = "▦";
        var isoGlow = Ds.Button(brushes, "isoglow.dev ↗", () => OpenUrl(IsoGlowUrl), ButtonKind.Ghost);
        isoGlow.Foreground = brushes.Accent;
        ToolTip.SetTip(isoGlow, Loc.T("Animacja startowa z wykorzystaniem ISO-GLOW"));
        FooterLeading = new StackPanel().Orientation(Orientation.Horizontal).Spacing(4).Children(
            Ds.Button(brushes, Loc.T("Animacja startowa"), () => _ = new SplashWindow(brushes, SplashMode.Demo).ShowDialog(this)),
            isoGlow);
        SetBody(
            new TextBlock().Text("Commander4K").FontSize(20).FontWeight(FontWeight.Bold).Foreground(brushes.FileForeground),
            new SelectableTextBlock().FontSize(12).Foreground(brushes.MutedForeground).Text(
                $"Wersja {AppVersion.Display}\n" +
                $".NET {Environment.Version} · {RuntimeInformation.ProcessArchitecture} · {RuntimeInformation.OSDescription}"),
            Message(OperatingSystem.IsWindows()
                ? Loc.T("Dwupanelowy menedżer plików dla Windows 11 inspirowany Norton, Midnight i Total Commanderem.")
                : Loc.T("Dwupanelowy menedżer plików inspirowany Norton, Midnight i Total Commanderem.")).Margin(0, 12, 0, 6),
            Message(Loc.T("Oprogramowanie open source na licencji MIT. © 2026 4Kprojekt.")),
            Ds.Notice(brushes, Loc.T("🤖 Projekt jest tworzony z pomocą sztucznej inteligencji (Claude Code). Kod generowany przez AI może zawierać błędy — zgłaszaj je na GitHubie.")),
            ButtonRow(
                ("GitHub", () => OpenUrl(RepositoryUrl), false),
                ("OK", () => Complete(true), true)));
    }

    public static void OpenUrl(string url)
    {
        using var _ = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }
}

/// <summary>Shows a release and, for the published single-file build, downloads, verifies and installs it.</summary>
public sealed class UpdateDialog : DialogWindow<bool>
{
    private readonly AppHost _host;
    private readonly UpdateInfo _update;
    private readonly ProgressBar _progress;
    private readonly TextBlock _status;
    private readonly Button _install;
    private CancellationTokenSource? _download;

    public UpdateDialog(AppHost host, SkinBrushes brushes, UpdateInfo update) : base(Loc.T("Dostępna aktualizacja"), brushes, 620)
    {
        _host = host;
        _update = update;
        var kind = UpdateService.DetectInstallKind(Environment.ProcessPath);
        var canInstall = kind != InstallKind.Development && update.AssetUrl is not null;
        _progress = new ProgressBar().Minimum(0).Maximum(1).IsVisible(false).Margin(0, 8, 0, 0).Foreground(brushes.Progress);
        _status = new TextBlock().TextWrapping(TextWrapping.Wrap).Margin(0, 6, 0, 0).Text(canInstall
            ? (kind == InstallKind.Msi
                ? Loc.T("Instalator MSI zostanie pobrany z GitHuba, sprawdzony sumą SHA-256 i uruchomiony (Windows może poprosić o zgodę administratora).")
                : Loc.T("Wersja przenośna: archiwum ZIP zostanie pobrane z GitHuba, sprawdzone sumą SHA-256 i podmienione."))
            : Loc.T("Ta kopia nie jest pojedynczym plikiem z wydania (np. uruchomiona przez dotnet run), więc pobierz nową wersję ze strony wydania."));
        _install = Ds.Button(brushes, Loc.T("Pobierz i zainstaluj"), async () => await InstallAsync(), ButtonKind.Primary).IsVisible(canInstall);
        FooterLeading = Ds.Button(brushes, Loc.T("Strona wydania"), () => AboutDialog.OpenUrl(update.PageUrl));

        SetBody(
            new TextBlock().Text($"{update.Name}{(update.IsPrerelease ? Loc.T("  (wersja testowa)") : "")}").FontSize(17).FontWeight(FontWeight.SemiBold).Foreground(brushes.FileForeground),
            Label($"Zainstalowana: {AppVersion.Display} → nowa: {update.Version}"),
            new ScrollViewer().MaxHeight(260).Margin(0, 6, 0, 0).Content(
                MarkdownRenderer.Render(string.IsNullOrWhiteSpace(update.Notes) ? Loc.T("(brak opisu zmian)") : update.Notes, brushes)),
            _progress,
            _status,
            FooterRow(
                Ds.Button(brushes, Loc.T("Pomiń tę wersję"), async () =>
                {
                    host.Settings.SkippedVersion = update.Version.ToString();
                    await host.SaveSettingsAsync();
                    Complete(false);
                }),
                Ds.Button(brushes, Loc.T("Później"), Close, canInstall ? ButtonKind.Secondary : ButtonKind.Primary),
                _install));
        Closed += (_, _) => _download?.Cancel();
    }

    private async Task InstallAsync()
    {
        var current = Environment.ProcessPath!;
        _install.IsEnabled = false;
        _progress.IsVisible = true;
        _download = new CancellationTokenSource();
        try
        {
            var progress = new Progress<(long Done, long Total)>(p =>
            {
                _progress.Value = p.Total > 0 ? (double)p.Done / p.Total : 0;
                _status.Text = Loc.T("Pobieranie… {0} z {1}", FileViewportCanvas.FormatSize(p.Done), FileViewportCanvas.FormatSize(p.Total));
            });
            var staging = Path.Combine(_host.DataDirectory, "data", "update");
            var downloaded = await _host.Updates.DownloadAsync(_update, staging, progress, _download.Token);
            _status.Text = Loc.T("Instalowanie…");
            if (UpdateService.DetectInstallKind(current) == InstallKind.Msi)
            {
                // The MSI replaces files in Program Files itself; it needs this process gone, so start it and exit.
                UpdateService.StartMsiInstall(downloaded);
            }
            else
            {
                await Task.Run(() => UpdateService.Install(UpdateService.ExtractExecutable(downloaded, staging), current));
                _status.Text = Loc.T("Zainstalowano {0}. Uruchamianie nowej wersji…", _update.Version);
                using (Process.Start(new ProcessStartInfo(current) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(current)! }))
                {
                }
            }

            Complete(true);
            Dispatcher.UIThread.Post(() => (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown());
        }
        catch (OperationCanceledException)
        {
            _status.Text = Loc.T("Przerwano pobieranie.");
        }
        catch (Exception ex) when (ex is UpdateException or IOException or UnauthorizedAccessException)
        {
            _status.Foreground = Brushes.Error;
            _status.Text = "⚠ " + ex.Message;
        }
        finally
        {
            _install.IsEnabled = true;
        }
    }
}
