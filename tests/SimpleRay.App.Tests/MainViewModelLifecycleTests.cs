using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using SimpleRay.App.Engine;
using SimpleRay.App.Infrastructure;
using SimpleRay.App.Localization;
using SimpleRay.App.Services;
using SimpleRay.App.ViewModels;
using SimpleRay.Core.Engine;
using SimpleRay.Core.Models;

namespace SimpleRay.App.Tests;

/// <summary>
/// MainViewModel built from test dependencies: no user data, no network, no real sing-box.
/// Covers the explicit lifecycle (no background work until Start, all of it stopped by
/// ShutdownAsync) and the main window's bindings against a real view model.
/// </summary>
[Collection(GlobalLocalizationCollection.Name)]
public sealed class MainViewModelLifecycleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sraytest_" + Guid.NewGuid().ToString("N"));

    public MainViewModelLifecycleTests()
    {
        Directory.CreateDirectory(_dir);
        // Safety net: anything still reaching for AppPaths lands in the temp dir, not %AppData%.
        AppPaths.DataDirOverride = Path.Combine(_dir, "data");
    }

    public void Dispose()
    {
        AppPaths.DataDirOverride = null;
        try { Directory.Delete(_dir, true); } catch { /* best-effort */ }
    }

    private sealed class IdleEngine : IVpnEngine
    {
        public EngineState State { get; private set; } = EngineState.Stopped;
        public event EventHandler<EngineState>? StateChanged;
        public void Report(EngineState state)
        {
            State = state;
            StateChanged?.Invoke(this, state);
        }
        public event EventHandler<string>? LogReceived { add { } remove { } }
        public Task StartAsync(string configJson, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoDialogs : IDialogService
    {
        public bool Confirm(string message, string title) => false;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "The engine and kill-switch are owned by the ConnectionController; ShutdownAsync disposes them.")]
    private MainViewModelDependencies Deps(IdleEngine? engine = null) => new()
    {
        Profiles = new ProfileStore(Path.Combine(_dir, "profiles.json")),
        Settings = new SettingsStore(Path.Combine(_dir, "settings.json")),
        Subscriptions = new SubscriptionStore(Path.Combine(_dir, "subscriptions.json")),
        Updates = new UpdateService(),
        SubscriptionService = new SubscriptionService(),
        Connection = new ConnectionController(engine ?? new IdleEngine(), new NoOpKillSwitch()),
        Dialogs = new NoDialogs(),
        Dispatcher = Dispatcher.CurrentDispatcher,
        Import = new ImportCoordinator(),
        ProxyProbe = new ProxyProbe(coreExe: Path.Combine(_dir, "none.exe"), workDir: Path.Combine(_dir, "probe")),
    };

    [Fact]
    public void Constructor_ReadsInjectedStores_AndLeavesUserDataAlone()
    {
        var userData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SimpleRay");
        var before = Snapshot(userData);
        new ProfileStore(Path.Combine(_dir, "profiles.json")).Save(new List<ProfileConfig>
        {
            new() { Tag = "Test server", Protocol = ProxyProtocol.VLESS, Server = "t.example", Port = 443, Uuid = "u", Raw = "vless://t" },
        });

        WindowXaml.RunOnSta(() =>
        {
            var vm = new MainViewModel(Deps());
            Assert.Equal("Test server", Assert.Single(vm.Profiles).Tag);
            ShutdownLikeMainWindow(vm);
        });

        Assert.Equal(before, Snapshot(userData));
    }

    [Fact]
    public void BackgroundWork_RunsOnlyBetweenStartAndShutdown()
    {
        WindowXaml.RunOnSta(() =>
        {
            var vm = new MainViewModel(Deps());
            Assert.False(vm.SubscriptionTimerRunning);
            Assert.False(vm.UpdateTimerRunning);

            vm.Start();
            Assert.True(vm.SubscriptionTimerRunning);
            Assert.True(vm.UpdateTimerRunning);

            ShutdownLikeMainWindow(vm);
            Assert.False(vm.SubscriptionTimerRunning);
            Assert.False(vm.UpdateTimerRunning);

            // Repeated shutdown and a late Start are harmless no-ops.
            ShutdownLikeMainWindow(vm);
            vm.Start();
            Assert.False(vm.SubscriptionTimerRunning);
            Assert.False(vm.UpdateTimerRunning);
        });
    }

    [Fact]
    public void ConnectionClock_FollowsRunningAndResetsAfterFault()
    {
        WindowXaml.RunOnSta(() =>
        {
            var engine = new IdleEngine();
            var vm = new MainViewModel(Deps(engine));
            void State(EngineState state)
            {
                engine.Report(state);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            }

            try
            {
                State(EngineState.Starting);
                Assert.False(vm.IsConnected);
                State(EngineState.Running);
                Assert.True(vm.IsConnected);
                Assert.True(SpinWait.SpinUntil(() => vm.Session.Duration != "00:00:00", TimeSpan.FromSeconds(4)));
                State(EngineState.Running);
                Assert.NotEqual("00:00:00", vm.Session.Duration);
                State(EngineState.Faulted);
                Assert.False(vm.IsConnected);
                Assert.Equal("00:00:00", vm.Session.Duration);
                Assert.Equal("—", vm.Session.Received);
                State(EngineState.Running);
                Assert.True(vm.IsConnected);
                State(EngineState.Stopped);
                Assert.Equal("00:00:00", vm.Session.Duration);
            }
            finally { ShutdownLikeMainWindow(vm); }
        });
    }

    [Fact]
    public void LanguageChange_ReachesTheViewModel_OnlyUntilShutdown()
    {
        WindowXaml.RunOnSta(() =>
        {
            var loc = LocalizationManager.Instance;
            var original = loc.CurrentCulture;
            var other = original == "ru" ? "en" : "ru";
            try
            {
                var vm = new MainViewModel(Deps());
                var changed = new List<string?>();
                vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

                loc.SetCulture(other, persist: false);
                Assert.Contains(nameof(MainViewModel.ConnectButtonText), changed);

                ShutdownLikeMainWindow(vm);
                changed.Clear();
                loc.SetCulture(original, persist: false);
                Assert.Empty(changed);
            }
            finally
            {
                loc.SetCulture(original, persist: false);
            }
        });
    }

    [Fact]
    public void AllSources_IncludesEmptyGroups_ReservesScrollSpace_AndFilters()
    {
        WindowXaml.RunOnSta(() =>
        {
            var deps = Deps();
            var subscriptions = new[] { "https://a.example/feed", "https://b.example/feed" };
            deps.Subscriptions.Save(subscriptions.Select(url => new SubscriptionEntry { Url = url }));
            deps.Profiles.Save(Enumerable.Range(1, 50).Select(i => new ProfileConfig
            {
                Tag = $"{i:D2} " + new string('A', 180), Server = "node.example", Port = 443, Subscription = subscriptions[0],
            }).ToList());
            var vm = new MainViewModel(deps);
            var window = WindowXaml.Load("MainWindow");
            try
            {
                window.DataContext = vm;
                Assert.Equal(ServerSourceKind.All, vm.SelectedSource?.Kind);
                var groups = vm.ServersView.Groups!.Cast<CollectionViewGroup>().ToArray();
                Assert.Equal(new[] { 50, 0 }, groups.Select(g => g.ItemCount));
                var source = (ServerSource)groups[0].Name;
                source.IsExpanded = true;
                var list = (ListBox)window.FindName("ServerList");
                // Layout just the real workspace, without attaching the tray icon to a native window.
                var panel = (Border)window.FindName("WorkspacePanel");
                ((Grid)panel.Parent).Children.Remove(panel);
                panel.DataContext = vm;
                var serversPanel = (DockPanel)((Grid)list.Parent).Parent;
                serversPanel.Visibility = Visibility.Visible;
                using var surface = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("Server list layout")
                { Width = 420, Height = 560, WindowStyle = 0 });
                surface.RootVisual = panel;
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                panel.Measure(new Size(420, 560));
                panel.Arrange(new Rect(0, 0, 420, 560));
                panel.UpdateLayout();
                var scroll = Descendants(list).OfType<ScrollViewer>().FirstOrDefault();
                Assert.True(scroll is not null, $"List {list.ActualWidth}×{list.ActualHeight}, panel {panel.ActualWidth}, {list.Visibility}, tree: {string.Join(",", Descendants(list).Select(v => v.GetType().Name).Take(20))}");
                var bar = Descendants(scroll).OfType<ScrollBar>().Single(x => x.Orientation == Orientation.Vertical);
                var content = Descendants(scroll).OfType<ScrollContentPresenter>().First();
                Assert.True(scroll.ScrollableHeight > 0);
                Assert.True(bar.ActualWidth > 0);
                Assert.True(content.TranslatePoint(new Point(content.ActualWidth, 0), scroll).X <=
                    bar.TranslatePoint(new Point(0, 0), scroll).X + 1);
                var add = (Button)window.FindName("AddButton");
                Assert.Equal(4, add.ContextMenu.Items.Count);
                Assert.All(add.ContextMenu.Items.Cast<MenuItem>(), item => Assert.NotNull(item.Icon));

                vm.SelectedSource = (ServerSource)groups[1].Name;
                Assert.Equal(0, Assert.Single(vm.ServersView.Groups!.Cast<CollectionViewGroup>()).ItemCount);
                panel.UpdateLayout();
                Assert.Contains(Descendants(list).OfType<Expander>(), expander =>
                    expander.DataContext is CollectionViewGroup { ItemCount: 0 });
                vm.SelectedSource = vm.Sources.First();
                Assert.Equal(2, vm.ServersView.Groups!.Count);
            }
            finally { window.Close(); ShutdownLikeMainWindow(vm); }
        });
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    [Fact]
    public void MainWindowBindings_ResolveAgainstTheViewModel()
    {
        var errors = new List<string>();
        WindowXaml.RunOnSta(() =>
        {
            // Without a debugger WPF traces bindings only after a refresh; it resets the switch,
            // so it goes first.
            PresentationTraceSources.Refresh();
            var listener = new CollectingListener(errors);
            var source = PresentationTraceSources.DataBindingSource;
            var oldLevel = source.Switch.Level;
            source.Listeners.Add(listener);
            source.Switch.Level = SourceLevels.Error;
            try
            {
                var vm = new MainViewModel(Deps());
                var window = WindowXaml.Load("MainWindow");
                window.DataContext = vm;
                window.Measure(new Size(1060, 820));
                window.Arrange(new Rect(0, 0, 1060, 820));
                window.UpdateLayout();
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                window.Close();
                ShutdownLikeMainWindow(vm);
            }
            finally
            {
                source.Listeners.Remove(listener);
                source.Switch.Level = oldLevel;
            }
        });

        Assert.True(errors.Count == 0, "Binding errors:\n" + string.Join("\n", errors));
    }

    /// <summary>
    /// Blocks the UI thread on shutdown exactly as MainWindow.Closed does; it must not deadlock,
    /// which is part of what these tests check.
    /// </summary>
    private static void ShutdownLikeMainWindow(MainViewModel vm) =>
        vm.ShutdownAsync().GetAwaiter().GetResult();

    private sealed class CollectingListener(List<string> sink) : TraceListener
    {
        public override void Write(string? message) { }
        public override void WriteLine(string? message)
        {
            if (message is not null) sink.Add(message);
        }
    }

    private static Dictionary<string, DateTime> Snapshot(string dir) =>
        Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .ToDictionary(f => f, File.GetLastWriteTimeUtc)
            : new Dictionary<string, DateTime>();
}
