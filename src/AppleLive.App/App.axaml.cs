using AppleLive.App.Composition;
using AppleLive.App.Views;
using AppleLive.Presentation.ViewModels;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Microsoft.Extensions.DependencyInjection;

namespace AppleLive.App;

public sealed class App : Application
{
    private ServiceProvider? _serviceProvider;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _serviceProvider = ServiceRegistration.BuildServiceProvider();
            var vm = _serviceProvider.GetRequiredService<MainWindowViewModel>();
            vm.ThemePreferenceChanged += (_, pref) => ApplyThemePreference(pref);

            var window = _serviceProvider.GetRequiredService<MainWindow>();
            window.DataContext = vm;
            desktop.MainWindow = window;

            desktop.ShutdownRequested += (_, _) => _serviceProvider?.Dispose();
            _ = InitializeAsync(vm);
        }

        base.OnFrameworkInitializationCompleted();
    }

    public void ApplyThemePreference(string? preference)
    {
        RequestedThemeVariant = preference?.Trim() switch
        {
            "Dark" => ThemeVariant.Dark,
            "Light" => ThemeVariant.Light,
            _ => ThemeVariant.Default
        };
    }

    private static async Task InitializeAsync(MainWindowViewModel vm)
    {
        try
        {
            await vm.InitializeAsync();
        }
        catch (Exception ex)
        {
            vm.BannerMessage = $"初始化异常（原有图库与原片未受影响）：{ex.Message}";
        }
    }
}
