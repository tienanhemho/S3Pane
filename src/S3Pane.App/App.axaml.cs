using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using S3Pane.App.Docking;
using S3Pane.App.Services;
using S3Pane.App.ViewModels;
using S3Pane.App.Views;
using S3Pane.Core.Abstractions;
using S3Pane.Infrastructure.DependencyInjection;
using S3Pane.TransferEngine;

namespace S3Pane.App;

public partial class App : Application
{
    private ServiceProvider? _serviceProvider;
    private bool _isShuttingDown;
    private bool _shutdownCompleted;
    private bool _startupInitialized;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var services = new ServiceCollection();
        ConfigureServices(services);
        _serviceProvider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Sweep any leftover external-open temp folders from prior crashed sessions immediately on startup
            _serviceProvider.GetRequiredService<ISecureTempFileManager>().CleanupStaleSessions();

            var mainVm = _serviceProvider.GetRequiredService<MainWindowViewModel>();
            var mainWindow = new MainWindow { DataContext = mainVm };
            var dialogService = (AvaloniaDialogService)_serviceProvider.GetRequiredService<IDialogService>();
            dialogService.AttachOwnerWindow(mainWindow);

            // Start async initialization (Master Password prompt, DB load, auto-connect) right after MainWindow opens
            // so modal dialogs always have a visible owner window and startup UI never blocks.
            mainWindow.Opened += (_, _) =>
            {
                if (_startupInitialized)
                {
                    return;
                }

                _startupInitialized = true;
                _ = InitializeMainWindowSafeAsync(mainVm);
            };

            desktop.MainWindow = mainWindow;
            desktop.ShutdownRequested += (_, e) =>
            {
                if (_shutdownCompleted)
                {
                    return;
                }

                e.Cancel = true;
                if (_isShuttingDown)
                {
                    return;
                }

                _isShuttingDown = true;
                _ = ShutdownAndCleanupAsync(desktop, mainVm);
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private async Task InitializeMainWindowSafeAsync(MainWindowViewModel mainVm)
    {
        try
        {
            await mainVm.InitializeAsync();
        }
        catch (Exception ex)
        {
            mainVm.StatusMessage = $"Startup initialization error: {ex.Message}";
        }
    }

    private async Task ShutdownAndCleanupAsync(IClassicDesktopStyleApplicationLifetime desktop, MainWindowViewModel mainVm)
    {
        try
        {
            mainVm.DockFactory.CleanupAllOpenTabs();
            if (_serviceProvider is not null)
            {
                await _serviceProvider.DisposeAsync();
                _serviceProvider = null;
            }
        }
        catch
        {
            // Best-effort cleanup before exit
        }
        finally
        {
            _shutdownCompleted = true;
            desktop.Shutdown();
        }
    }

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddS3PaneInfrastructure();
        services.AddS3PaneTransferEngine();

        services.AddSingleton<ThumbnailPipelineService>();
        services.AddSingleton<AvaloniaDialogService>();
        services.AddSingleton<IDialogService>(sp => sp.GetRequiredService<AvaloniaDialogService>());
        services.AddSingleton<IMfaCodeProvider, AvaloniaMfaCodeProvider>();
        services.AddSingleton<SecureObjectOpenerService>();

        services.AddSingleton<AccountExplorerToolViewModel>();
        services.AddSingleton<TransferQueueToolViewModel>();
        services.AddSingleton<ObjectPreviewToolViewModel>();
        services.AddSingleton<ObjectHeadersToolViewModel>();
        services.AddSingleton<VersionsToolViewModel>();
        services.AddSingleton<PermissionsToolViewModel>();
        services.AddSingleton<EventLogToolViewModel>();
        services.AddSingleton<MainDockFactory>();
        services.AddSingleton<MainWindowViewModel>();
    }
}
