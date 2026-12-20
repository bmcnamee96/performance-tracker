using System.Windows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PerformanceTracker.Core.Configuration;
using PerformanceTracker.Core.Interfaces;
using PerformanceTracker.Core.Services;
using PerformanceTracker.Desktop.Services;
using PerformanceTracker.Infrastructure.Logging;
using PerformanceTracker.Infrastructure.Services;
using PerformanceTracker.Infrastructure.Storage;

namespace PerformanceTracker.Desktop;

public partial class App : System.Windows.Application
{
    private IHost? _host;
    private TrayIconService? _trayIconService;
    private SingleInstanceGuard? _instanceGuard;
    private bool _exiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool startMinimized = e.Args.Any(arg => string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase));
        string databasePath = GetDatabasePath();

        // Claim the database before anything starts collecting. A second launch (another build included) hands off to
        // the running copy: a normal launch asks it to show its window, a --minimized launch at sign-in just exits.
        _instanceGuard = SingleInstanceGuard.TryAcquire(databasePath, showExisting: !startMinimized);
        if (_instanceGuard is null)
        {
            Shutdown();
            return;
        }

        _host = Host.CreateDefaultBuilder()
            .ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.Sources.Clear();
                configuration.SetBasePath(AppContext.BaseDirectory);
                configuration.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);
                configuration.AddJsonFile("appsettings.Development.json", optional: true, reloadOnChange: true);
            })
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddDebug();
                logging.AddFilter<AgentLoggerProvider>(category: null, LogLevel.Information);
            })
            .ConfigureServices((context, services) =>
            {
                services.Configure<CollectorSettings>(context.Configuration.GetSection("Collector"));
                services.Configure<RetentionSettings>(context.Configuration.GetSection("Retention"));
                services.Configure<AgentLogSettings>(context.Configuration.GetSection("AgentLog"));

                services.AddSingleton<IDiagnosisService, SimpleDiagnosisService>();
                services.AddSingleton<IEventDetector>(serviceProvider =>
                    new ThresholdEventDetector(
                        serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<CollectorSettings>>().Value,
                        serviceProvider.GetRequiredService<IDiagnosisService>()));

                services.AddSingleton<IMetricCollector, WindowsPerformanceCollector>();
                services.AddSingleton<IForegroundAppTracker, ForegroundWindowTracker>();
                services.AddSingleton(_ => new SqliteSampleRepository(databasePath));

                services.AddSingleton(provider => new AgentLogWriter(
                    provider.GetRequiredService<SqliteSampleRepository>().DatabasePath,
                    provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentLogSettings>>().Value,
                    provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<RetentionSettings>>().Value));
                services.AddSingleton<ILoggerProvider, AgentLoggerProvider>();
                services.AddSingleton<IT3ProcessRunner, T3ProcessRunner>();
                services.AddSingleton(provider => new T3AgentLauncher(
                    provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentLogSettings>>().Value,
                    provider.GetRequiredService<IT3ProcessRunner>()));
                services.AddSingleton<AgentAnalysisDialogService>();

                services.AddSingleton<ISampleRepository>(provider => provider.GetRequiredService<SqliteSampleRepository>());
                services.AddSingleton<IProcessInventory, WindowsProcessInventory>();
                services.AddSingleton<IProcessTerminator, WindowsProcessTerminator>();
                services.AddSingleton<WslMonitor>();
                services.AddSingleton<ProcessOverviewService>();
                services.AddSingleton(_ => new ProcessActionsService(System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PerformanceTracker", "process-actions.json")));
                services.AddSingleton<AppsView>();
                services.AddSingleton<DashboardView>();
                services.AddSingleton<StartupEntryReader>();
                services.AddSingleton<StartupAppsView>();
                services.AddSingleton(_ => new T3AgentReader(T3AgentReader.DefaultDatabasePath));
                services.AddSingleton<AgentsView>();
                services.AddSingleton(provider => new StorageScanner(StorageRoots.FromEnvironment(
                    System.IO.Path.GetDirectoryName(provider.GetRequiredService<SqliteSampleRepository>().DatabasePath)!)));
                services.AddSingleton<DriveSpaceWorker>();
                services.AddSingleton<StorageView>();
                services.AddSingleton<UserSettingsStore>();
                services.AddSingleton<AlertService>();
                services.AddSingleton<TimelineView>();
                services.AddSingleton<SettingsView>();

                services.AddSingleton<MonitoringState>();
                services.AddSingleton<TrayIconService>();
                // Hosted services stop in reverse order so monitoring can close its episode first.
                services.AddHostedService<AgentLogLifetime>();
                services.AddHostedService<MonitoringWorker>();
                services.AddHostedService<RetentionWorker>();
                services.AddHostedService(provider => provider.GetRequiredService<DriveSpaceWorker>());
                services.AddSingleton<MainWindow>();
            })
            .Build();

        await _host.StartAsync();

        MainWindow mainWindow = _host.Services.GetRequiredService<MainWindow>();
        _trayIconService = _host.Services.GetRequiredService<TrayIconService>();
        AlertService alerts = _host.Services.GetRequiredService<AlertService>();
        alerts.Start(mainWindow.ShowAppFromAlert);
        _trayIconService.Initialize(
            () => mainWindow.ShowFromTray(),
            alerts.Pause,
            () =>
            {
                _exiting = true;
                mainWindow.PrepareForExit();
                Shutdown();
            });

        MainWindow = mainWindow;
        if (!startMinimized)
        {
            mainWindow.Show();
        }

        _instanceGuard.ListenForShowRequests(() => mainWindow.Dispatcher.InvokeAsync(() =>
        {
            // The window is closed once exit has started and can't be shown again.
            if (!_exiting)
            {
                mainWindow.ShowFromTray();
            }
        }));

        await _host.Services.GetRequiredService<AppsView>().OfferResumeAsync(mainWindow);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _exiting = true;
        _trayIconService?.Dispose();

        try
        {
            // WPF exits when this callback returns. Give the host time to drain the log first.
            _host?.StopAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // The host exceeded the shutdown budget.
        }
        finally
        {
            _host?.Dispose();
            // Release last, so a new copy can't start until this one has finished writing.
            _instanceGuard?.Dispose();
            base.OnExit(e);
        }
    }

    private static string GetDatabasePath() =>
        Environment.GetEnvironmentVariable("PERFORMANCE_TRACKER_DATABASE") ??
        System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PerformanceTracker",
            "performance-tracker.db");
}
