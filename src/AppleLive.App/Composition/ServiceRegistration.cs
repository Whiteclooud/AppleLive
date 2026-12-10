using AppleLive.App.Views;
using AppleLive.Core.Abstractions;
using AppleLive.Device.Windows.Wpd;
using AppleLive.Infrastructure;
using AppleLive.Infrastructure.Engines;
using AppleLive.Infrastructure.Imaging;
using AppleLive.Infrastructure.Importing;
using AppleLive.Infrastructure.Media;
using AppleLive.Infrastructure.Persistence;
using AppleLive.Infrastructure.Restoring;
using AppleLive.Infrastructure.Scanning;
using AppleLive.Presentation.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AppleLive.App.Composition;

public static class ServiceRegistration
{
    public static ServiceProvider BuildServiceProvider(
        string? appDataOverride = null,
        IPhoneMediaSource? phoneSourceOverride = null)
    {
        var services = new ServiceCollection();
        ConfigureServices(services, appDataOverride, phoneSourceOverride);
        return services.BuildServiceProvider();
    }

    public static void ConfigureServices(
        IServiceCollection services,
        string? appDataOverride = null,
        IPhoneMediaSource? phoneSourceOverride = null)
    {
        var paths = new AppDataPaths(appDataOverride);
        services.AddSingleton(paths);

        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddConsole();
        });

        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IAppSettingsStore, AtomicJsonSettingsStore>();
        services.AddSingleton<ILibraryVolumeMonitor, LibraryVolumeMonitor>();
        services.AddSingleton<ILibraryStore, SqliteLibraryStore>();
        services.AddSingleton<IImageMetadataReader, MetadataExtractorReader>();
        services.AddSingleton<ILibraryScanner, FileSystemLibraryScanner>();

        if (phoneSourceOverride is not null)
        {
            services.AddSingleton(phoneSourceOverride);
        }
        else
        {
            services.AddSingleton<IPhoneMediaSource, WpdPhoneMediaSource>();
        }

        services.AddSingleton<IEngineManager, CoreEngineManager>();
        services.AddSingleton<IThumbnailService, WicShellThumbnailService>();
        services.AddSingleton<IImportCoordinator, TransactionalImportCoordinator>();
        services.AddSingleton<IRestoreCoordinator, Zip64RestoreCoordinator>();

        services.AddSingleton<TimelineViewModel>();
        services.AddSingleton<FoldersViewModel>();
        services.AddSingleton<LightboxViewModel>();
        services.AddSingleton<TasksViewModel>();
        services.AddSingleton<EnginesViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<MainWindowViewModel>(sp => new MainWindowViewModel(
            sp.GetRequiredService<ILibraryStore>(),
            sp.GetRequiredService<ILibraryScanner>(),
            sp.GetRequiredService<ILibraryVolumeMonitor>(),
            sp.GetRequiredService<IImportCoordinator>(),
            sp.GetRequiredService<IRestoreCoordinator>(),
            sp.GetRequiredService<IAppSettingsStore>(),
            sp.GetRequiredService<TimelineViewModel>(),
            sp.GetRequiredService<FoldersViewModel>(),
            sp.GetRequiredService<LightboxViewModel>(),
            sp.GetRequiredService<TasksViewModel>(),
            sp.GetRequiredService<EnginesViewModel>(),
            sp.GetRequiredService<SettingsViewModel>(),
            paths.BaseDirectory));

        services.AddTransient<MainWindow>();
    }
}
