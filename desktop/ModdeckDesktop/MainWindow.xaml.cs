using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ModdeckDesktop;

public partial class MainWindow : Window
{
    private const string AllGamesLabel = "All games";

    private readonly ApiClient _api = new();
    private readonly ObservableCollection<ModItem> _mods = new();
    private readonly ObservableCollection<GameCount> _games = new();
    private readonly ObservableCollection<ToastItem> _toasts = new();

    private readonly string _settingsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Moddeck");
    private string _settingsPath => Path.Combine(_settingsDir, "settings.json");
    private string _savedServer = "";
    private bool _rememberServer = true;

    private UserInfo? _user;
    private string _query = "";
    private string _filterGame = "";
    private bool _mineOnly;
    private bool _suppressGameSelection;
    private bool _serverReady;
    private bool _initialLoadDone;

    private CancellationTokenSource? _listCts;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _streamCts;
    private CancellationTokenSource? _uploadCts;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private int _listRequestId;
    private bool _streamConnected;
    private string _liveText = "Connecting…";

    private string? _uploadPath;
    private long _uploadSize;
    private long _maxUploadBytes = 300L * 1024 * 1024;
    private bool _uploading;
    private bool _authBusy;
    private bool _showPlainLoginPassword;
    private ModItem? _detailMod;
    private readonly Dictionary<string, DateTime> _selfDeleted = new();
    private int _emptyAction = 1; // 1 upload, 2 clear filters, 3 retry
    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();
        ModsList.ItemsSource = _mods;
        GamesList.ItemsSource = _games;
        ToastsList.ItemsSource = _toasts;

        LoadSettings();
        var startUrl = _rememberServer && !string.IsNullOrWhiteSpace(_savedServer) ? _savedServer : AppInfo.DefaultServer;
        if (!_api.SetBaseUrl(startUrl)) _api.SetBaseUrl(AppInfo.DefaultServer);

        ServerUrlBox.Text = _api.DisplayUrl;
        RememberServerCheck.IsChecked = _rememberServer;
        UpdateServerLabels();
        NavList.SelectedIndex = 0;
        SetAuthMode(false);
        UpdateAuthUi();
        UpdateLiveUi();

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        PreviewKeyDown += MainWindow_PreviewKeyDown;
    }

    /* ============================== Settings ============================== */

    private sealed class SettingsModel
    {
        public string Server { get; set; } = "";
        public bool Remember { get; set; } = true;
    }

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(_settingsPath)) return;
            var model = JsonSerializer.Deserialize<SettingsModel>(File.ReadAllText(_settingsPath, Encoding.UTF8));
            if (model != null)
            {
                _savedServer = model.Server ?? "";
                _rememberServer = model.Remember;
            }
        }
        catch
        {
            // A broken settings file should never stop the app from starting.
        }
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(_settingsDir);
            var model = new SettingsModel { Server = _rememberServer ? _api.DisplayUrl : "", Remember = _rememberServer };
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(model), Encoding.UTF8);
        }
        catch
        {
            // Non-fatal: the app keeps working with the current server for this session.
        }
    }

    private void UpdateServerLabels()
    {
        var url = _api.DisplayUrl;
        TitleServerChip.Text = _serverReady ? $"Connected · {url}" : url;
        TitleServerChip.Foreground = _serverReady ? FindBrush("LimeBrush") : FindBrush("MutedBrush");
        ServerAddressHint.Text = url;
        ServerUrlBox.Text = url;
    }

    private Brush FindBrush(string key) => (Brush)FindResource(key);

    private static string FormatBytes(long bytes) => ModItem.FormatBytes(bytes);

    /* ================================ Startup ============================== */

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        _ = ToastLoopAsync();
        var reachable = await CheckServerAsync();
        if (reachable)
        {
            _serverReady = true;
            UpdateServerLabels();
            try { _user = await _api.GetMeAsync(_lifetimeCts.Token); } catch { _user = null; }
            try
            {
                var info = await _api.GetAppInfoAsync(_lifetimeCts.Token);
                if (info.MaxUploadBytes > 0) _maxUploadBytes = info.MaxUploadBytes;
            }
            catch { }
            UpdateAuthUi();
            await RefreshLibraryAsync(showLoading: true);
        }
        else
        {
            _serverReady = false;
            UpdateServerLabels();
            ShowDisconnectedState();
            OpenAuth(showServerSettings: true, initialMessage: $"Can't reach a Moddeck server at {_api.DisplayUrl}. Start the server, or enter its address below and press Apply.");
        }
        StartEventStream();
        _initialLoadDone = true;
    }

    private async Task<bool> CheckServerAsync()
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            return await _api.CheckHealthAsync(cts.Token);
        }
        catch
        {
            return false;
        }
    }

    private void ShowDisconnectedState()
    {
        _mods.Clear();
        LoadingState.Visibility = Visibility.Collapsed;
        ModsScroll.Visibility = Visibility.Collapsed;
        EmptyState.Visibility = Visibility.Visible;
        EmptyTitle.Text = "Can't reach the Moddeck server.";
        EmptyText.Text = $"Nothing is answering at {_api.DisplayUrl}. Start the server with \"python server.py\", then hit Try again — or point the app at a different server in Server settings.";
        EmptyActionButton.Content = "Try again";
        _emptyAction = 3;
        FooterStatus.Text = "Offline · no server connection";
    }

    /* ============================== Live stream ============================ */

    private void StartEventStream()
    {
        if (_streamCts != null) return;
        _streamCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _ = Task.Run(() => EventStreamLoopAsync(_streamCts.Token));
    }

    private async Task EventStreamLoopAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var handle = await _api.OpenEventStreamAsync(ct).ConfigureAwait(false);
                await DispatchAsync(() =>
                {
                    _streamConnected = true;
                    _liveText = "Live · new mods appear instantly";
                    UpdateLiveUi();
                    if (_initialLoadDone) _ = RefreshLibraryAsync(false, true);
                });
                delay = TimeSpan.FromSeconds(1);

                using var reader = new StreamReader(handle.Stream, Encoding.UTF8);
                var data = new StringBuilder();
                while (!ct.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line == null) break;
                    if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        if (data.Length > 0) data.Append('\n');
                        data.Append(line[5..].TrimStart());
                    }
                    else if (line.Length == 0 && data.Length > 0)
                    {
                        var payload = data.ToString();
                        data.Clear();
                        await DispatchAsync(() => HandleLiveEvent(payload));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Connection dropped; retry below.
            }

            if (ct.IsCancellationRequested) break;
            await DispatchAsync(() =>
            {
                _streamConnected = false;
                _liveText = "Reconnecting to live feed…";
                UpdateLiveUi();
            });
            try { await Task.Delay(delay, ct).ConfigureAwait(false); } catch { break; }
            delay = TimeSpan.FromSeconds(Math.Min(6, delay.TotalSeconds + 1));
        }

        if (!ct.IsCancellationRequested)
        {
            await DispatchAsync(() =>
            {
                _streamConnected = false;
                _liveText = "Reconnecting to live feed…";
                UpdateLiveUi();
            });
        }
    }

    private Task DispatchAsync(Action action)
    {
        if (_closing) return Task.CompletedTask;
        return Dispatcher.InvokeAsync(action).Task;
    }

    private void UpdateLiveUi()
    {
        LiveText.Text = _streamConnected ? "Live" : (_liveText.StartsWith("Live") ? "Connecting…" : _liveText);
        if (_streamConnected)
        {
            LivePill.Background = FindBrush("LimeSoftBrush");
            LivePill.BorderBrush = FindBrush("LimeBorderBrush");
            LiveDot.Fill = FindBrush("LimeBrush");
            LiveText.Foreground = FindBrush("LimeBrush");
        }
        else
        {
            var amber = FindBrush("AmberBrush");
            LivePill.Background = new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xC8, 0x57));
            LivePill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xC8, 0x57));
            LiveDot.Fill = amber;
            LiveText.Foreground = amber;
        }
    }

    private void HandleLiveEvent(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "mod:new" && root.TryGetProperty("mod", out var modEl))
            {
                var mod = JsonSerializer.Deserialize<ModItem>(modEl.GetRawText(), JsonOptions);
                if (mod == null) return;
                var own = _user != null && mod.Author.Id == _user.Id;
                mod.IsOwned = own;
                OnIncomingMod(mod, own);
            }
            else if (type == "mod:download" && root.TryGetProperty("id", out var idEl))
            {
                var id = idEl.GetString();
                var downloads = root.TryGetProperty("downloads", out var dEl) ? dEl.GetInt32() : 0;
                ApplyDownloadCount(id, downloads);
            }
            else if (type == "mod:deleted" && root.TryGetProperty("id", out var delIdEl))
            {
                var id = delIdEl.GetString() ?? "";
                ModItem? deleted = null;
                if (root.TryGetProperty("mod", out var deletedEl))
                {
                    try { deleted = JsonSerializer.Deserialize<ModItem>(deletedEl.GetRawText(), JsonOptions); } catch { }
                }
                OnRemoteDelete(id, deleted);
            }
        }
        catch
        {
            // Ignore malformed events; the next refresh will reconcile.
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /* ============================== Library feed =========================== */

    private string CurrentSort => SortCombo.SelectedIndex switch
    {
        1 => "trending",
        2 => "downloads",
        _ => "new",
    };

    private bool MatchesFilters(ModItem mod)
    {
        if (_mineOnly && (_user == null || mod.Author.Id != _user.Id)) return false;
        if (!string.IsNullOrEmpty(_filterGame) && !string.Equals(mod.Game, _filterGame, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrWhiteSpace(_query))
        {
            var haystack = $"{mod.Name} {mod.Game} {mod.Summary} {mod.Version} {string.Join(' ', mod.Tags)} {mod.AuthorName}".ToLowerInvariant();
            if (!haystack.Contains(_query.Trim().ToLowerInvariant())) return false;
        }
        return true;
    }

    private async Task RefreshLibraryAsync(bool showLoading = false, bool silent = false)
    {
        if (!_serverReady)
        {
            if (silent) return;
        }
        _listCts?.Cancel();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _listCts = cts;
        var reqId = ++_listRequestId;
        var ct = cts.Token;
        var invalidateToken = Guid.NewGuid();

        if (showLoading || _mods.Count == 0)
        {
            LoadingState.Visibility = Visibility.Visible;
            ModsScroll.Visibility = Visibility.Collapsed;
        }
        EmptyState.Visibility = Visibility.Collapsed;

        try
        {
            var data = await _api.GetModsAsync(_query, _filterGame, CurrentSort, _mineOnly, ct);
            if (reqId != _listRequestId) return;
            _serverReady = true;
            UpdateServerLabels();
            LoadingState.Visibility = Visibility.Collapsed;
            _mods.Clear();
            foreach (var mod in data.Mods)
            {
                mod.IsOwned = _user != null && mod.Author.Id == _user.Id;
                _mods.Add(mod);
            }
            UpdateGames(data.Games);
            UpdateLibraryChrome();
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested) return;
            // A timeout (not a cancel) falls through to the error state.
            if (reqId == _listRequestId) HandleLibraryError("The server took too long to answer.", silent);
        }
        catch (Exception ex)
        {
            if (reqId != _listRequestId) return;
            HandleLibraryError(ex.Message, silent);
        }
    }

    private void HandleLibraryError(string message, bool silent)
    {
        LoadingState.Visibility = Visibility.Collapsed;
        _serverReady = false;
        UpdateServerLabels();
        if (silent && _mods.Count > 0)
        {
            AddToast("Connection problem", message, "", "#FFC857", "#2A2210", "#17130A", isError: true);
            FooterStatus.Text = "Could not refresh right now";
            return;
        }
        ModsScroll.Visibility = Visibility.Collapsed;
        EmptyState.Visibility = Visibility.Visible;
        EmptyTitle.Text = "Could not load the library.";
        EmptyText.Text = message;
        EmptyActionButton.Content = "Try again";
        _emptyAction = 3;
        FooterStatus.Text = "Offline · no server connection";
    }

    private void UpdateGames(IEnumerable<GameCount> games)
    {
        var list = games.ToList();
        var total = list.Sum(g => g.Count);
        _suppressGameSelection = true;
        _games.Clear();
        _games.Add(new GameCount { Name = AllGamesLabel, Count = total });
        foreach (var game in list) _games.Add(game);
        var wanted = 0;
        if (!string.IsNullOrEmpty(_filterGame))
        {
            var index = _games.ToList().FindIndex(g => string.Equals(g.Name, _filterGame, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) wanted = index;
            else _filterGame = "";
        }
        GamesList.SelectedIndex = wanted;
        _suppressGameSelection = false;
    }

    private void UpdateLibraryChrome()
    {
        var count = _mods.Count;
        if (count == 0)
        {
            ModsScroll.Visibility = Visibility.Collapsed;
            EmptyState.Visibility = Visibility.Visible;
            if (_mineOnly && _user != null)
            {
                EmptyTitle.Text = "No uploads yet.";
                EmptyText.Text = "Mods you publish will show up here. Pick a game, drop in your file, and everyone sees it instantly.";
                EmptyActionButton.Content = "Upload a mod";
                _emptyAction = 1;
            }
            else if (!string.IsNullOrWhiteSpace(_query) || !string.IsNullOrEmpty(_filterGame))
            {
                EmptyTitle.Text = "No mods match that.";
                var filterBits = new List<string>();
                if (!string.IsNullOrEmpty(_filterGame)) filterBits.Add($"the game \u201c{_filterGame}\u201d");
                if (!string.IsNullOrWhiteSpace(_query)) filterBits.Add($"the search \u201c{_query.Trim()}\u201d");
                EmptyText.Text = $"Nothing in the library matches {string.Join(" and ", filterBits)} right now. Try another search or clear the filters.";
                EmptyActionButton.Content = "Clear filters";
                _emptyAction = 2;
            }
            else
            {
                EmptyTitle.Text = "The library is warming up.";
                EmptyText.Text = "Be the first to share a mod. Pick the game, attach a file, and it appears for everyone instantly.";
                EmptyActionButton.Content = "Upload the first mod";
                _emptyAction = 1;
            }
            FooterStatus.Text = "No mods to show";
            return;
        }

        EmptyState.Visibility = Visibility.Collapsed;
        ModsScroll.Visibility = Visibility.Visible;
        var bits = new List<string> { $"{count} mod{(count == 1 ? "" : "s")}" };
        if (_mineOnly) bits.Add("in your uploads");
        if (!string.IsNullOrEmpty(_filterGame)) bits.Add($"for {_filterGame}");
        if (!string.IsNullOrWhiteSpace(_query)) bits.Add($"matching \u201c{_query.Trim()}\u201d");
        FooterStatus.Text = string.Join(" ", bits);
    }

    /* ============================ Incoming events ========================== */

    private void ApplyDownloadCount(string? id, int downloads)
    {
        if (string.IsNullOrEmpty(id)) return;
        var mod = _mods.FirstOrDefault(m => m.Id == id);
        if (mod != null) mod.Downloads = downloads;
        if (_detailMod != null && _detailMod.Id == id) _detailMod.Downloads = downloads;
    }

    private void OnIncomingMod(ModItem mod, bool own)
    {
        var existing = _mods.FirstOrDefault(m => m.Id == mod.Id);
        if (existing != null)
        {
            existing.Downloads = mod.Downloads;
            return;
        }
        if (!own)
        {
            AddToast($"New mod: {mod.Name}", $"{mod.Game} · by {mod.AuthorName}", mod.Monogram, mod.AccentHex, mod.StartHex, mod.EndHex, modId: mod.Id);
        }
        if (MatchesFilters(mod) && _serverReady)
        {
            _mods.Insert(0, mod);
            if (_games.Count > 0) _games[0].Count += 1;
            UpdateLibraryChrome();
        }
        _ = RefreshLibraryAsync(false, silent: true);
    }

    private void OnRemoteDelete(string id, ModItem? deleted)
    {
        // Our own delete already shows its own confirmation toast; don't double up when the event echoes back.
        var wasSelf = _selfDeleted.Remove(id);
        var existing = _mods.FirstOrDefault(m => m.Id == id);
        if (existing == null && _detailMod?.Id != id)
        {
            _ = RefreshLibraryAsync(false, silent: true);
            return;
        }
        var name = existing?.Name ?? deleted?.Name ?? "A mod";
        var game = existing?.Game ?? deleted?.Game ?? "the library";
        if (existing != null) _mods.Remove(existing);
        if (_detailMod?.Id == id) CloseModDetail();
        UpdateLibraryChrome();
        if (!wasSelf)
            AddToast("A mod was removed", $"{name} ({game}) was taken down by its creator.", "", "#FF8A8A", "#2A1618", "#160C0E", isError: true);
        _ = RefreshLibraryAsync(false, silent: true);
    }

    /* ================================ Toasts =============================== */

    private void AddToast(string title, string text, string monogram, string accent, string start, string end, bool isError = false, string? modId = null)
    {
        while (_toasts.Count >= 4) _toasts.RemoveAt(0);
        _toasts.Add(new ToastItem
        {
            Title = title,
            Text = text,
            Monogram = string.IsNullOrEmpty(monogram) ? "!" : monogram,
            AccentHex = accent,
            StartHex = start,
            EndHex = end,
            IsError = isError,
            ModId = modId,
            ExpiresAt = DateTime.UtcNow.AddSeconds(isError ? 6 : 5.5),
        });
        // Auto-dismiss after a few seconds (pause not needed for the desktop's lightweight toasts).
        var added = _toasts[^1];
        _ = DismissToastLaterAsync(added);
    }

    private async Task DismissToastLaterAsync(ToastItem item)
    {
        try
        {
            await Task.Delay(5600, _lifetimeCts.Token);
            if (_toasts.Contains(item)) _toasts.Remove(item);
        }
        catch (OperationCanceledException) { }
    }

    private async Task ToastLoopAsync()
    {
        while (!_lifetimeCts.IsCancellationRequested)
        {
            try { await Task.Delay(800, _lifetimeCts.Token); } catch { break; }
            if (_toasts.Count > 0 && !_closing)
            {
                await DispatchAsync(() =>
                {
                    var expired = _toasts.Where(t => t.ExpiresAt <= DateTime.UtcNow).ToList();
                    foreach (var item in expired) _toasts.Remove(item);
                });
            }
        }
    }

    private void Toast_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ToastItem toast })
        {
            _toasts.Remove(toast);
            if (!string.IsNullOrEmpty(toast.ModId))
            {
                var mod = _mods.FirstOrDefault(m => m.Id == toast.ModId);
                if (mod != null) OpenModDetail(mod);
            }
        }
    }

    /* =========================== Window & library UI ======================= */

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        var maximized = WindowState == WindowState.Maximized;
        MaximizeGlyph.Data = Geometry.Parse(maximized ? "M2,0 L10,0 L10,8 M0,2 L8,2 L8,10 L0,10 Z" : "M0,0 L10,0 L10,10 L0,10 Z");
        RootGrid.Margin = maximized ? new Thickness(7) : new Thickness(0);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private async void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_closing) return;
        _closing = true;
        _lifetimeCts.Cancel();
        _listCts?.Cancel();
        _searchCts?.Cancel();
        _streamCts?.Cancel();
        _uploadCts?.Cancel();
        _api.Dispose();
        await Task.CompletedTask;
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_detailMod != null) { CloseModDetail(); e.Handled = true; return; }
            if (UploadOverlay.Visibility == Visibility.Visible && !_uploading) { CloseUpload(); e.Handled = true; return; }
            if (AuthOverlay.Visibility == Visibility.Visible) { CloseAuth(); e.Handled = true; return; }
        }
        var typing = Keyboard.FocusedElement is TextBox || Keyboard.FocusedElement is PasswordBox || Keyboard.FocusedElement is ComboBox;
        if (!typing && e.Key == Key.OemQuestion || (!typing && e.Key == Key.Divide))
        {
            if (AuthOverlay.Visibility != Visibility.Visible && UploadOverlay.Visibility != Visibility.Visible && _detailMod == null)
            {
                SearchBox.Focus();
                SearchBox.SelectAll();
                e.Handled = true;
            }
        }
    }

    private async void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!_initialLoadDone) return;
        _searchCts?.Cancel();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _searchCts = cts;
        try { await Task.Delay(240, cts.Token); } catch (OperationCanceledException) { return; }
        _query = SearchBox.Text.Trim();
        if (_serverReady) await RefreshLibraryAsync(false);
    }

    private async void SortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialLoadDone || !_serverReady || SortCombo.SelectedIndex < 0) return;
        await RefreshLibraryAsync(false);
    }

    private async void GamesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressGameSelection) return;
        if (GamesList.SelectedItem is not GameCount game) return;
        var newFilter = game.Name == AllGamesLabel ? "" : game.Name;
        if (newFilter == _filterGame) return;
        _filterGame = newFilter;
        if (_initialLoadDone && _serverReady) await RefreshLibraryAsync(false);
    }

    private async void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NavList.SelectedIndex < 0) return;
        var wantMine = NavList.SelectedIndex == 1;
        if (wantMine && _user == null)
        {
            _suppressGameSelection = true;
            NavList.SelectedIndex = 0;
            _suppressGameSelection = false;
            OpenAuth();
            return;
        }
        if (_mineOnly == wantMine) return;
        _mineOnly = wantMine;
        MineButton.Tag = _mineOnly ? "active" : null;
        UpdatePageChrome();
        if (_initialLoadDone && _serverReady) await RefreshLibraryAsync(false);
    }

    private async void MineButton_Click(object sender, RoutedEventArgs e)
    {
        if (_user == null) { OpenAuth(); return; }
        _mineOnly = !_mineOnly;
        SyncMineChrome();
        if (_serverReady) await RefreshLibraryAsync(false);
    }

    private void SyncMineChrome()
    {
        _suppressGameSelection = true;
        NavList.SelectedIndex = _mineOnly ? 1 : 0;
        _suppressGameSelection = false;
        MineButton.Tag = _mineOnly ? "active" : null;
        UpdatePageChrome();
    }

    private void UpdatePageChrome()
    {
        if (_mineOnly)
        {
            PageEyebrow.Text = "YOUR UPLOADS";
            PageTitle.Text = "My uploads";
            PageSubtitle.Text = "Everything you have published to the library.";
        }
        else
        {
            PageEyebrow.Text = "LIVE LIBRARY";
            PageTitle.Text = "Discover";
            PageSubtitle.Text = "New mods land here the second they are published.";
        }
    }

    private void ModsScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0) return;
        ModsScroll.ScrollToVerticalOffset(ModsScroll.VerticalOffset - e.Delta * 0.65);
        e.Handled = true;
    }

    private void ModsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModsList.SelectedItem is ModItem mod)
        {
            Dispatcher.BeginInvoke(new Action(() => ModsList.SelectedItem = null), DispatcherPriority.Background);
            OpenModDetail(mod);
        }
    }

    private async void EmptyActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_emptyAction == 1)
        {
            OpenUpload();
            return;
        }
        if (_emptyAction == 2)
        {
            _query = "";
            _filterGame = "";
            SearchPlaceholder.Visibility = Visibility.Visible;
            if (SearchBox.Text.Length > 0) SearchBox.Text = "";
            if (_games.Count > 0)
            {
                _suppressGameSelection = true;
                GamesList.SelectedIndex = 0;
                _suppressGameSelection = false;
            }
            await RefreshLibraryAsync(false);
            return;
        }

        // Retry connection.
        FooterStatus.Text = "Trying to reach the server…";
        var ok = await CheckServerAsync();
        _serverReady = ok;
        UpdateServerLabels();
        if (!ok)
        {
            ShowDisconnectedState();
            return;
        }
        try { _user = await _api.GetMeAsync(_lifetimeCts.Token); } catch { _user = null; }
        UpdateAuthUi();
        if (!_initialLoadDone) _initialLoadDone = true;
        StartEventStream();
        await RefreshLibraryAsync(showLoading: true);
    }

    private async void OpenAuthFromSidebar_Click(object sender, RoutedEventArgs e)
    {
        if (_user != null) return;
        if (!await CheckServerAsync())
        {
            OpenAuth(showServerSettings: true, initialMessage: $"Can't reach a Moddeck server at {_api.DisplayUrl}. Check that it is running, or change the server address below.");
            return;
        }
        OpenAuth();
    }

    private async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        try { await _api.LogoutAsync(_lifetimeCts.Token); } catch { }
        _user = null;
        _mineOnly = false;
        SyncMineChrome();
        UpdateAuthUi();
        if (_serverReady) await RefreshLibraryAsync(false);
        AddToast("Signed out", "See you next time.", "", "#C8F75A", "#1B2910", "#0E1409");
    }

    private void UpdateAuthUi()
    {
        var signedIn = _user != null;
        GuestPanel.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        UserPanel.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        MineButton.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        if (signedIn && _user != null)
        {
            SidebarAvatarText.Text = _user.Initial;
            SidebarUserName.Text = _user.Username;
            SidebarUserEmail.Text = _user.Email;
        }
        else
        {
            _mineOnly = false;
            SyncMineChrome();
        }
    }

    /* ============================== Mod detail ============================= */

    private void OpenModDetail(ModItem mod)
    {
        _detailMod = mod;
        ModDetailOverlay.DataContext = mod;
        DetailDeleteButton.Visibility = mod.IsOwned ? Visibility.Visible : Visibility.Collapsed;
        DetailGuestNote.Visibility = mod.IsOwned ? Visibility.Collapsed : Visibility.Visible;
        DetailDownloadLabel.Text = $"Download {FormatBytes(mod.SizeBytes)}";
        ModDetailOverlay.Visibility = Visibility.Visible;
    }

    private void CloseModDetail()
    {
        ModDetailOverlay.Visibility = Visibility.Collapsed;
        ModDetailOverlay.DataContext = null;
        _detailMod = null;
    }

    private void CloseModDetail_Click(object sender, RoutedEventArgs e) => CloseModDetail();

    private void ModDetailOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, ModDetailOverlay)) CloseModDetail();
    }

    private async void DetailDelete_Click(object sender, RoutedEventArgs e)
    {
        var mod = _detailMod;
        if (mod == null || !mod.IsOwned) return;
        var confirm = MessageBox.Show(this, $"Delete \u201c{mod.Name}\u201d for everyone?\n\nThis removes it from every screen and deletes the uploaded file. This cannot be undone.",
            "Delete mod", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;
        _selfDeleted[mod.Id] = DateTime.UtcNow;
        try
        {
            await _api.DeleteModAsync(mod.Id, _lifetimeCts.Token);
            if (_mods.Contains(mod)) _mods.Remove(mod);
            if (_detailMod?.Id == mod.Id) CloseModDetail();
            UpdateLibraryChrome();
            AddToast("Mod deleted", $"{mod.Name} was removed from the library.", "", "#FF8A8A", "#2A1618", "#160C0E", isError: true);
            _ = RefreshLibraryAsync(false, silent: true);
        }
        catch (Exception ex)
        {
            _selfDeleted.Remove(mod.Id);
            AddToast("Could not delete that mod", ex.Message, "", "#FF8A8A", "#2A1618", "#160C0E", isError: true);
        }
    }

    private void DetailDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_detailMod != null) _ = DownloadModAsync(_detailMod);
    }

    private void DownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ModItem mod }) _ = DownloadModAsync(mod);
    }

    private async Task DownloadModAsync(ModItem mod)
    {
        if (mod.IsDownloading) return;
        mod.IsDownloading = true;
        try
        {
            if (!_serverReady && !await CheckServerAsync())
            {
                AddToast("Could not download", "The server is offline right now.", mod.Monogram, mod.AccentHex, mod.StartHex, mod.EndHex, isError: true);
                return;
            }
            var before = mod.Downloads;
            await _api.DownloadModAsync(mod, null, _lifetimeCts.Token);
            AddToast("Download complete", $"{mod.Name} was saved to Downloads\\Moddeck", mod.Monogram, mod.AccentHex, mod.StartHex, mod.EndHex, modId: mod.Id);
            // The server bumps the counter and broadcasts mod:download; only add it locally when that event has not landed yet.
            if (mod.Downloads == before) mod.Downloads = before + 1;
        }
        catch (Exception ex)
        {
            AddToast("Could not download", ex.Message, mod.Monogram, mod.AccentHex, mod.StartHex, mod.EndHex, isError: true);
        }
        finally
        {
            mod.IsDownloading = false;
        }
    }

    /* ================================= Auth ================================ */

    private void SetAuthMode(bool register)
    {
        if (LoginPanel == null || RegisterPanel == null) return;
        LoginPanel.Visibility = register ? Visibility.Collapsed : Visibility.Visible;
        RegisterPanel.Visibility = register ? Visibility.Visible : Visibility.Collapsed;
        if (register)
        {
            AuthEyebrow.Text = "JOIN MODDECK — IT'S FREE";
            AuthHeading.Text = "Create your account";
            AuthSub.Text = "One account for the website and desktop app. Publish your first mod in under a minute.";
        }
        else
        {
            AuthEyebrow.Text = "WELCOME BACK";
            AuthHeading.Text = "Sign in to Moddeck";
            AuthSub.Text = "Pick up where you left off, upload mods, and keep your library in sync.";
        }
        LoginError.Visibility = Visibility.Collapsed;
        RegisterError.Visibility = Visibility.Collapsed;
    }

    private void OpenAuth(bool showServerSettings = false, string? initialMessage = null)
    {
        LoginError.Visibility = Visibility.Collapsed;
        RegisterError.Visibility = Visibility.Collapsed;
        ServerPanel.Visibility = showServerSettings ? Visibility.Visible : Visibility.Collapsed;
        ServerUrlBox.Text = _api.DisplayUrl;
        RememberServerCheck.IsChecked = _rememberServer;
        ServerTestResult.Text = "";
        if (!string.IsNullOrEmpty(initialMessage))
        {
            LoginErrorText.Text = initialMessage;
            LoginError.Visibility = Visibility.Visible;
            ServerTestResult.Text = initialMessage;
            ServerTestResult.Foreground = FindBrush("AmberBrush");
        }
        AuthOverlay.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (showServerSettings) ServerUrlBox.Focus();
            else if (RegisterPanel.Visibility == Visibility.Visible) RegUsername.Focus();
            else LoginIdentifier.Focus();
        }), DispatcherPriority.Input);
    }

    private void CloseAuth()
    {
        if (_authBusy) return;
        AuthOverlay.Visibility = Visibility.Collapsed;
        LoginError.Visibility = Visibility.Collapsed;
        RegisterError.Visibility = Visibility.Collapsed;
    }

    private void CloseAuth_Click(object sender, RoutedEventArgs e) => CloseAuth();

    private void SwitchToRegister_Click(object sender, RoutedEventArgs e)
    {
        SetAuthMode(true);
        RegUsername.Focus();
    }

    private void SwitchToLogin_Click(object sender, RoutedEventArgs e)
    {
        SetAuthMode(false);
        LoginIdentifier.Focus();
    }

    private void AuthTab_Checked(object sender, RoutedEventArgs e)
    {
        if (LoginPanel == null || RegisterPanel == null) return;
        SetAuthMode(ReferenceEquals(sender, RegisterTab));
    }

    private static void ShowAuthError(Border box, TextBlock text, string message)
    {
        text.Text = message;
        box.Visibility = Visibility.Visible;
    }

    private void SetAuthBusy(bool busy, bool login)
    {
        _authBusy = busy;
        LoginButton.IsEnabled = !busy;
        RegisterButton.IsEnabled = !busy;
        LoginButtonLabel.Text = busy && login ? "Signing in…" : "Sign in";
        RegisterButtonLabel.Text = busy && !login ? "Creating account…" : "Create my account";
    }

    private void LoginField_Changed(object sender, TextChangedEventArgs e)
    {
        LoginError.Visibility = Visibility.Collapsed;
    }

    private void LoginPassword_PasswordChanged(object sender, RoutedEventArgs e)
    {
        LoginError.Visibility = Visibility.Collapsed;
        if (_showPlainLoginPassword && LoginPasswordPlain.Text != LoginPassword.Password)
            LoginPasswordPlain.Text = LoginPassword.Password;
    }

    private void LoginPasswordPlain_TextChanged(object sender, TextChangedEventArgs e)
    {
        LoginError.Visibility = Visibility.Collapsed;
        if (_showPlainLoginPassword && LoginPassword.Password != LoginPasswordPlain.Text)
            LoginPassword.Password = LoginPasswordPlain.Text;
    }

    private void ToggleLoginPassword_Click(object sender, RoutedEventArgs e)
    {
        _showPlainLoginPassword = LoginShowPassword.IsChecked == true;
        if (_showPlainLoginPassword)
        {
            LoginPasswordPlain.Text = LoginPassword.Password;
            LoginPassword.Visibility = Visibility.Collapsed;
            LoginPasswordPlain.Visibility = Visibility.Visible;
            LoginPasswordPlain.Focus();
            LoginPasswordPlain.CaretIndex = LoginPasswordPlain.Text.Length;
        }
        else
        {
            LoginPassword.Password = LoginPasswordPlain.Text;
            LoginPasswordPlain.Visibility = Visibility.Collapsed;
            LoginPassword.Visibility = Visibility.Visible;
            LoginPassword.Focus();
        }
    }

    private void RegText_Changed(object sender, TextChangedEventArgs e) => RegisterError.Visibility = Visibility.Collapsed;
    private void RegPassword_Changed(object sender, RoutedEventArgs e) => RegisterError.Visibility = Visibility.Collapsed;

    private async void LoginButton_Click(object sender, RoutedEventArgs e)
    {
        if (_authBusy) return;
        var identifier = LoginIdentifier.Text.Trim();
        var password = _showPlainLoginPassword ? LoginPasswordPlain.Text : LoginPassword.Password;
        if (identifier.Length == 0 || password.Length == 0)
        {
            ShowAuthError(LoginError, LoginErrorText, "Enter your username/email and password.");
            return;
        }
        SetAuthBusy(true, login: true);
        LoginError.Visibility = Visibility.Collapsed;
        try
        {
            var user = await _api.LoginAsync(identifier, password, _lifetimeCts.Token);
            await CompleteAuthAsync(user, "login");
        }
        catch (ApiException ex)
        {
            ShowAuthError(LoginError, LoginErrorText, ex.Message);
        }
        catch (Exception ex)
        {
            ShowAuthError(LoginError, LoginErrorText, $"Could not reach the server. {ex.Message}");
        }
        finally
        {
            SetAuthBusy(false, login: true);
        }
    }

    private async void RegisterButton_Click(object sender, RoutedEventArgs e)
    {
        if (_authBusy) return;
        var username = RegUsername.Text.Trim();
        var email = RegEmail.Text.Trim();
        var password = RegPassword.Password;
        if (!System.Text.RegularExpressions.Regex.IsMatch(username, "^[A-Za-z0-9_]{3,20}$"))
        {
            ShowAuthError(RegisterError, RegisterErrorText, "Username must be 3–20 characters using letters, numbers, or underscores.");
            RegUsername.Focus();
            return;
        }
        if (!System.Text.RegularExpressions.Regex.IsMatch(email, @"^[^@\s]+@[^@\s]+\.[^@\s]{2,}$"))
        {
            ShowAuthError(RegisterError, RegisterErrorText, "Enter a valid email address.");
            RegEmail.Focus();
            return;
        }
        if (password.Length < 8)
        {
            ShowAuthError(RegisterError, RegisterErrorText, "Password must be at least 8 characters long.");
            RegPassword.Focus();
            return;
        }
        SetAuthBusy(true, login: false);
        RegisterError.Visibility = Visibility.Collapsed;
        try
        {
            var user = await _api.RegisterAsync(username, email, password, _lifetimeCts.Token);
            await CompleteAuthAsync(user, "register");
        }
        catch (ApiException ex)
        {
            ShowAuthError(RegisterError, RegisterErrorText, ex.Message);
        }
        catch (Exception ex)
        {
            ShowAuthError(RegisterError, RegisterErrorText, $"Could not reach the server. {ex.Message}");
        }
        finally
        {
            SetAuthBusy(false, login: false);
        }
    }

    private async Task CompleteAuthAsync(UserInfo user, string mode)
    {
        _user = user;
        _serverReady = true;
        UpdateServerLabels();
        LoginPassword.Clear();
        LoginPasswordPlain.Clear();
        RegPassword.Clear();
        RegUsername.Clear();
        RegEmail.Clear();
        UpdateAuthUi();
        AuthOverlay.Visibility = Visibility.Collapsed;
        var initial = string.IsNullOrEmpty(user.Username) ? "M" : user.Username[..1].ToUpperInvariant();
        AddToast(mode == "register" ? $"Welcome to Moddeck, {user.Username}!" : $"Welcome back, {user.Username}!",
            mode == "register" ? "Your account is ready on the web and desktop." : "You are signed in and synced.",
            initial, "#C8F75A", "#1B2910", "#0E1409");
        if (_initialLoadDone) await RefreshLibraryAsync(false, silent: true);
    }

    /* =========================== Server settings =========================== */

    private void ServerToggle_Click(object sender, RoutedEventArgs e)
    {
        var show = ServerPanel.Visibility != Visibility.Visible;
        ServerPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ServerUrlBox.Text = _api.DisplayUrl;
        ServerTestResult.Text = "";
    }

    private async void ApplyServer_Click(object sender, RoutedEventArgs e)
    {
        var input = ServerUrlBox.Text.Trim();
        if (!ApiClient.TryNormalizeBaseUrl(input, out var normalized))
        {
            ServerTestResult.Text = "Enter a full address like http://127.0.0.1:8080";
            ServerTestResult.Foreground = FindBrush("DangerBrush");
            return;
        }
        var previous = _api.BaseUrl;
        _api.SetBaseUrl(normalized);
        ServerTestResult.Text = "Checking the server…";
        ServerTestResult.Foreground = FindBrush("MutedBrush");
        var ok = await CheckServerAsync();
        if (!ok)
        {
            _api.SetBaseUrl(previous);
            ServerUrlBox.Text = _api.DisplayUrl;
            ServerTestResult.Text = $"No Moddeck server answered at {normalized.TrimEnd('/')}.";
            ServerTestResult.Foreground = FindBrush("DangerBrush");
            return;
        }
        _rememberServer = RememberServerCheck.IsChecked == true;
        if (_rememberServer) _savedServer = _api.DisplayUrl;
        SaveSettings();
        _serverReady = true;
        UpdateServerLabels();
        ServerTestResult.Text = "Connected. You can now sign in or create an account.";
        ServerTestResult.Foreground = FindBrush("LimeBrush");
        _user = null;
        UpdateAuthUi();
        try { _user = await _api.GetMeAsync(_lifetimeCts.Token); } catch { _user = null; }
        UpdateAuthUi();
        if (_user != null) AuthOverlay.Visibility = Visibility.Collapsed;
        if (!_initialLoadDone)
        {
            _initialLoadDone = true;
            StartEventStream();
        }
        await RefreshLibraryAsync(showLoading: true);
    }

    /* ================================ Upload =============================== */

    private void QuickGamesToggle_Click(object sender, RoutedEventArgs e)
    {
        QuickGamesPanel.Visibility = QuickGamesPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private void QuickGame_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string game })
        {
            UpGame.Text = game;
            QuickGamesPanel.Visibility = Visibility.Collapsed;
            UpName.Focus();
        }
    }

    private void SetUploadFieldError(Control? control, bool invalid)
    {
        if (control == null) return;
        if (invalid)
        {
            control.BorderBrush = FindBrush("DangerBrush");
            control.BorderThickness = new Thickness(1.5);
        }
        else
        {
            control.ClearValue(BorderBrushProperty);
            control.ClearValue(BorderThicknessProperty);
        }
    }

    private void ClearUploadErrors()
    {
        UploadError.Visibility = Visibility.Collapsed;
        SetUploadFieldError(UpGame, false);
        SetUploadFieldError(UpName, false);
        SetUploadFieldError(UpVersion, false);
        SetUploadFieldError(UpSummary, false);
        FileDropZone.BorderBrush = FindBrush("BorderStrongBrush");
        FileDropZone.BorderThickness = new Thickness(1.5);
    }

    private void ShowUploadError(string message, Control? field = null, bool file = false)
    {
        UploadErrorText.Text = message;
        UploadError.Visibility = Visibility.Visible;
        if (field != null)
        {
            SetUploadFieldError(field, true);
            field.Focus();
        }
        if (file)
        {
            FileDropZone.BorderBrush = FindBrush("DangerBrush");
            FileDropZone.BorderThickness = new Thickness(1.5);
        }
    }

    private void OpenUpload()
    {
        if (_user == null)
        {
            if (!_serverReady)
            {
                OpenAuth(showServerSettings: true, initialMessage: $"Connect to a Moddeck server first ({_api.DisplayUrl}).");
                return;
            }
            OpenAuth();
            AddToast("Sign in to upload", "Create a free account or log in, then hit Upload a mod again.", "", "#C8F75A", "#1B2910", "#0E1409");
            return;
        }
        ResetUploadForm();
        UploadOverlay.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(new Action(() => UpGame.Focus()), DispatcherPriority.Input);
    }

    private void OpenUpload_Click(object sender, RoutedEventArgs e) => OpenUpload();

    private void ResetUploadForm()
    {
        UpGame.Text = "";
        UpName.Text = "";
        UpVersion.Text = "1.0.0";
        UpSummary.Text = "";
        UpDescription.Text = "";
        UpTags.Text = "";
        SummaryCount.Text = "0/200";
        DescriptionCount.Text = "0/2000";
        QuickGamesPanel.Visibility = Visibility.Collapsed;
        ClearUploadErrors();
        ClearSelectedFile();
        UploadProgressPanel.Visibility = Visibility.Collapsed;
        UploadProgressBar.Width = 0;
        UploadProgressPct.Text = "0%";
        UploadProgressLabel.Text = "Uploading your mod…";
        UploadLimitLabel.Text = $"Any file type · up to {FormatBytes(_maxUploadBytes)}";
    }

    private void CloseUpload()
    {
        if (_uploading)
        {
            var cancel = MessageBox.Show(this, "Stop this upload and discard the form?", "Cancel upload", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (cancel != MessageBoxResult.Yes) return;
            try { _uploadCts?.Cancel(); } catch { }
        }
        UploadOverlay.Visibility = Visibility.Collapsed;
        ResetUploadForm();
    }

    private void CloseUpload_Click(object sender, RoutedEventArgs e) => CloseUpload();

    private void UpField_Changed(object sender, TextChangedEventArgs e)
    {
        if (sender == UpGame) SetUploadFieldError(UpGame, false);
        else if (sender == UpName) SetUploadFieldError(UpName, false);
        else if (sender == UpVersion) SetUploadFieldError(UpVersion, false);
        else if (sender == UpSummary) SetUploadFieldError(UpSummary, false);
        if (UploadError.Visibility == Visibility.Visible) UploadError.Visibility = Visibility.Collapsed;
    }

    private void UpSummary_TextChanged(object sender, TextChangedEventArgs e)
    {
        SummaryCount.Text = $"{UpSummary.Text.Length}/200";
        if (UploadError.Visibility == Visibility.Visible) UploadError.Visibility = Visibility.Collapsed;
        SetUploadFieldError(UpSummary, false);
    }

    private void UpDescription_TextChanged(object sender, TextChangedEventArgs e)
    {
        DescriptionCount.Text = $"{UpDescription.Text.Length}/2000";
    }

    private void ClearSelectedFile()
    {
        _uploadPath = null;
        _uploadSize = 0;
        FileEmptyPanel.Visibility = Visibility.Visible;
        FileSelectedPanel.Visibility = Visibility.Collapsed;
        FileDropZone.BorderBrush = FindBrush("BorderStrongBrush");
    }

    private bool SetUploadFile(string path)
    {
        if (_uploading) return false;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                ShowUploadError("That file no longer exists. Pick it again.", file: true);
                return false;
            }
            if (info.Length <= 0)
            {
                ShowUploadError($"\u201c{info.Name}\u201d is empty. Choose a file that contains your mod.", file: true);
                return false;
            }
            if (info.Length > _maxUploadBytes)
            {
                ShowUploadError($"\u201c{info.Name}\u201d is {FormatBytes(info.Length)}. The upload limit is {FormatBytes(_maxUploadBytes)}.", file: true);
                return false;
            }
            _uploadPath = info.FullName;
            _uploadSize = info.Length;
            SelectedFileName.Text = info.Name;
            SelectedFileSize.Text = $"{FormatBytes(info.Length)} · ready to upload";
            FileEmptyPanel.Visibility = Visibility.Collapsed;
            FileSelectedPanel.Visibility = Visibility.Visible;
            FileDropZone.BorderBrush = FindBrush("LimeBorderBrush");
            UploadError.Visibility = Visibility.Collapsed;
            return true;
        }
        catch (Exception ex)
        {
            ShowUploadError($"Could not read that file: {ex.Message}", file: true);
            return false;
        }
    }

    private void BrowseFile_Click(object sender, RoutedEventArgs e)
    {
        if (_uploading) return;
        var dialog = new OpenFileDialog
        {
            Title = "Choose the mod file to upload",
            Filter = "Mod archives (*.zip;*.7z;*.rar;*.pak;*.jar)|*.zip;*.7z;*.rar;*.pak;*.jar|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) == true) SetUploadFile(dialog.FileName);
    }

    private void FileDropZone_Click(object sender, MouseButtonEventArgs e)
    {
        if (_uploading) return;
        if (e.OriginalSource is DependencyObject source && IsWithin<Button>(source)) return;
        BrowseFile_Click(sender, e);
    }

    private static bool IsWithin<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source != null)
        {
            if (source is T) return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private void RemoveFile_Click(object sender, RoutedEventArgs e)
    {
        if (_uploading) return;
        ClearSelectedFile();
    }

    private void FileDropZone_DragOver(object sender, DragEventArgs e)
    {
        if (_uploading || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }
        e.Effects = DragDropEffects.Copy;
        FileDropZone.BorderBrush = FindBrush("LimeBrush");
        e.Handled = true;
    }

    private void FileDropZone_DragLeave(object sender, DragEventArgs e)
    {
        if (_uploadPath == null) FileDropZone.BorderBrush = FindBrush("BorderStrongBrush");
        else FileDropZone.BorderBrush = FindBrush("LimeBorderBrush");
    }

    private void FileDropZone_Drop(object sender, DragEventArgs e)
    {
        if (_uploading) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) SetUploadFile(files[0]);
        e.Handled = true;
    }

    private async void PublishButton_Click(object sender, RoutedEventArgs e)
    {
        if (_uploading) return;
        ClearUploadErrors();
        var game = UpGame.Text.Trim();
        var name = UpName.Text.Trim();
        var version = UpVersion.Text.Trim();
        if (version.Length == 0) { version = "1.0.0"; UpVersion.Text = version; }
        var summary = UpSummary.Text.Trim();

        if (game.Length == 0) { ShowUploadError("Tell people which game this mod is for.", UpGame); return; }
        if (game.Length > 60) { ShowUploadError("Game name is too long (60 characters max).", UpGame); return; }
        if (name.Length < 2) { ShowUploadError("Give your mod a name (at least 2 characters).", UpName); return; }
        if (!System.Text.RegularExpressions.Regex.IsMatch(version, @"^[A-Za-z0-9._+\- ]{1,24}$"))
        {
            ShowUploadError("Version can use letters, numbers, dots, dashes, plus signs, and spaces.", UpVersion);
            return;
        }
        if (summary.Length < 8) { ShowUploadError("Add a short summary (at least 8 characters) so people know what it does.", UpSummary); return; }
        if (_uploadPath == null || _uploadSize <= 0)
        {
            ShowUploadError("Choose the mod file you want to upload.", file: true);
            return;
        }
        if (_uploadSize > _maxUploadBytes)
        {
            ShowUploadError($"That file is too large. The upload limit is {FormatBytes(_maxUploadBytes)}.", file: true);
            return;
        }

        var form = new UploadForm
        {
            Name = name,
            Game = game,
            Version = version,
            Summary = summary,
            Description = UpDescription.Text.Trim(),
            Tags = UpTags.Text.Trim(),
            Filename = System.IO.Path.GetFileName(_uploadPath),
            SizeBytes = _uploadSize,
            FilePath = _uploadPath,
        };

        _uploading = true;
        _uploadCts = new CancellationTokenSource();
        PublishButton.IsEnabled = false;
        PublishButtonLabel.Text = "Publishing…";
        UploadCancelButton.IsEnabled = false;
        UploadProgressPanel.Visibility = Visibility.Visible;
        UploadProgressLabel.Text = "Uploading your mod…";
        UploadProgressBar.Width = 0;
        UploadProgressPct.Text = "0%";
        SetUploadBusyFields(true);

        var progress = new Progress<double>(fraction =>
        {
            var pct = (int)Math.Round(Math.Clamp(fraction, 0, 1) * 100);
            UploadProgressBar.Width = Math.Max(0, (UploadBodyWidth() - 2) * Math.Clamp(fraction, 0, 1));
            UploadProgressPct.Text = $"{pct}%";
            UploadProgressLabel.Text = pct >= 100 ? "Finishing up on the server…" : "Uploading your mod…";
        });

        try
        {
            var mod = await _api.UploadModAsync(form, progress, _uploadCts.Token);
            mod.IsOwned = true;
            UploadProgressBar.Width = UploadBodyWidth();
            UploadProgressPct.Text = "100%";
            _uploading = false;
            UploadOverlay.Visibility = Visibility.Collapsed;
            ResetUploadForm();

            // The uploader already knows it is live; show it and let the SSE event confirm it for everyone else.
            var existing = _mods.FirstOrDefault(m => m.Id == mod.Id);
            if (existing == null)
            {
                if (MatchesFilters(mod))
                {
                    _mods.Insert(0, mod);
                    if (_games.Count > 0) _games[0].Count += 1;
                    UpdateLibraryChrome();
                }
                AddToast("Published — it is live for everyone!", $"{mod.Name} for {mod.Game} just appeared on every screen.",
                    mod.Monogram, mod.AccentHex, mod.StartHex, mod.EndHex, modId: mod.Id);
            }
            await RefreshLibraryAsync(false, silent: true);
            ModsScroll.ScrollToTop();
        }
        catch (OperationCanceledException)
        {
            AddToast("Upload cancelled", "No changes were made.", "", "#FFC857", "#2A2210", "#17130A", isError: true);
        }
        catch (Exception ex)
        {
            ShowUploadError(ex.Message, UpSummary);
            UploadProgressPanel.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _uploading = false;
            _uploadCts?.Dispose();
            _uploadCts = null;
            PublishButton.IsEnabled = true;
            PublishButtonLabel.Text = "Publish mod";
            UploadCancelButton.IsEnabled = true;
            SetUploadBusyFields(false);
        }
    }

    private double UploadBodyWidth()
    {
        // Progress bar sits inside the upload card's padded scroll content.
        var width = UploadScroll.ActualWidth > 0 ? UploadScroll.ActualWidth - 38 : 640;
        return Math.Max(120, width - 30);
    }

    private void SetUploadBusyFields(bool busy)
    {
        UpGame.IsEnabled = !busy;
        UpName.IsEnabled = !busy;
        UpVersion.IsEnabled = !busy;
        UpSummary.IsEnabled = !busy;
        UpDescription.IsEnabled = !busy;
        UpTags.IsEnabled = !busy;
    }
}
