using ServiceLib.V2FlashL;
using V2FlashL.Integration;
using v2rayN.Desktop.Common;
using v2rayN.Desktop.ViewModels;
using v2rayN.Desktop.Views;

namespace v2rayN.Desktop;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);

        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
        Dispatcher.UIThread.UnhandledException += Dispatcher_UnhandledException;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var viewLocator = SimpleViewLocator.Instance;
        DataTemplates.Add(viewLocator);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (!Design.IsDesignMode)
            {
                AppManager.Instance.InitComponents();
                V2FlashLTheme.Apply(ConfigTextHandler.Config.UiItem.CurrentTheme);
                V2FlashLHost.Current = new V2FlashLHostImpl();
                _ = V2FlashLHost.Current.RecoverEgressGuardAsync();
                V2FlashLHostImpl.DialogHandler = async urls =>
                {
                    var viewModel = new SubscriptionModeViewModel(urls);
                    var ok = await AppManager.Instance.WindowDialog.ShowDialogAsync(viewModel);
                    return ok == true ? viewModel.SelectedMode : null;
                };
                DataContext = StatusBarViewModel.Instance;
            }

            if (!Design.IsDesignMode && ConfigTextHandler.Config.UiItem.CurrentLanguage.IsNullOrEmpty())
            {
                var languageWindow = new FirstRunLanguageWindow();
                desktop.MainWindow = languageWindow;
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                languageWindow.Closed += (_, _) =>
                {
                    RefreshTrayMenu();
                    ShowKillSwitchIntroThenMain(viewLocator, desktop);
                };
            }
            else
            {
                ShowKillSwitchIntroThenMain(viewLocator, desktop);
            }

            if (OperatingSystem.IsMacOS())
            {
                Current?.TryGetFeature<IActivatableLifetime>()?.Activated += OnMacOSActivated;
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    // The tray menu is created with App.axaml before the first-run language is
    // chosen; x:Static headers were already resolved with the old culture.
    // Update them after the language window closes. Order matches App.axaml:
    // 0 show, 1 show/hide, 2 kill switch, 3 sep, 4 diagnostics, 5 sep,
    // 6 add server, 7 sub update, 8 sep, 9 exit.
    internal void RefreshTrayMenu()
    {
        var icons = TrayIcon.GetIcons(this);
        var menu = icons?.FirstOrDefault()?.Menu;
        if (menu is null)
        {
            return;
        }
        var items = menu.Items.OfType<NativeMenuItem>().ToList();
        if (items.Count < 10)
        {
            return;
        }
        items[0].Header = ResUI.TbDisplayGUI;
        items[1].Header = ResUI.menuShowOrHideMainWindow;
        items[4].Header = Thread.CurrentThread.CurrentUICulture.TwoLetterISOLanguageName == "ru"
            ? "Собрать диагностический лог"
            : "Collect diagnostic log";
        items[6].Header = ResUI.menuAddServerViaClipboard;
        items[7].Header = ResUI.menuSubUpdate;
        items[9].Header = ResUI.menuExit;
    }

    private static void ShowKillSwitchIntroThenMain(SimpleViewLocator viewLocator, IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (ConfigTextHandler.Config.V2FlashLItem?.HardKillSwitchIntroShown == true)
        {
            ShowOnboardingThenMain(viewLocator, desktop);
            return;
        }

        var intro = new HardKillSwitchIntroWindow();
        desktop.MainWindow = intro;
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        intro.Closed += (_, _) =>
        {
            (Current as App)?.RefreshTrayMenu();
            ShowOnboardingThenMain(viewLocator, desktop);
        };
        intro.Show();
    }

    private static void ShowOnboardingThenMain(SimpleViewLocator viewLocator, IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (ConfigTextHandler.Config.V2FlashLItem?.OnboardingShown == true)
        {
            CreateMainWindow(viewLocator, desktop);
            desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
            return;
        }

        var docs = new V2FlashLDocWindow(
            V2FlashLDocs.SubscriptionTitle,
            V2FlashLDocs.SubscriptionBody,
            markOnboardingShown: true);
        desktop.MainWindow = docs;
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        docs.Closed += (_, _) =>
        {
            CreateMainWindow(viewLocator, desktop);
            desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
        };
        docs.Show();
    }

    private static void CreateMainWindow(SimpleViewLocator viewLocator, IClassicDesktopStyleApplicationLifetime desktop)
    {
        var mainWindowViewModel = new MainWindowViewModel();
        var mainWindow = (MainWindow)viewLocator.Build(mainWindowViewModel);
        mainWindow.ViewModel = mainWindowViewModel;
        desktop.MainWindow = mainWindow;
        mainWindow.Show();
    }

    #region MacOS Activation

    private void OnMacOSActivated(object? sender, ActivatedEventArgs args)
    {
        if (args.Kind != ActivationKind.Reopen)
        {
            return;
        }

        if ((ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow is not MainWindow mainWindow)
        {
            return;
        }

        var isMiniaturized = MacAppUtils.IsWindowMiniaturized(mainWindow);

        Dispatcher.UIThread.Post(() =>
        {
            if (isMiniaturized)
            {
                RestoreMacOSAccessoryPolicyAfterMiniaturize(mainWindow);
                mainWindow.ShowHideWindow(true);
                return;
            }

            if (!ConfigTextHandler.Config.UiItem.MacOSShowInDock)
            {
                MacAppUtils.SetActivationPolicyAccessory();
            }

            mainWindow.ShowHideWindow(true);
        });
    }

    private static void RestoreMacOSAccessoryPolicyAfterMiniaturize(MainWindow mainWindow)
    {
        if (ConfigTextHandler.Config.UiItem.MacOSShowInDock)
        {
            return;
        }

        mainWindow
            .GetObservable(Window.WindowStateProperty)
            .Skip(1)
            .Where(state => state != WindowState.Minimized)
            .Take(1)
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(_ => QueueMacOSAccessoryPolicyRestore(mainWindow));
    }

    private static void QueueMacOSAccessoryPolicyRestore(MainWindow mainWindow)
    {
        // AppKit may keep isMiniaturized set until the Dock restore animation finishes.
        DispatcherTimer.RunOnce(() => RestoreMacOSAccessoryPolicy(mainWindow), TimeSpan.FromMilliseconds(300));
    }

    private static void RestoreMacOSAccessoryPolicy(MainWindow mainWindow)
    {
        if (ConfigTextHandler.Config.UiItem.MacOSShowInDock || MacAppUtils.IsWindowMiniaturized(mainWindow))
        {
            return;
        }

        MacAppUtils.SetActivationPolicyAccessory();
        mainWindow.Activate();
        mainWindow.Focus();
    }

    #endregion MacOS Activation

    #region App Event

    private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject != null)
        {
            Logging.SaveLog("CurrentDomain_UnhandledException", (Exception)e.ExceptionObject);
        }
    }

    private void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Logging.SaveLog("TaskScheduler_UnobservedTaskException", e.Exception);
    }

    private void Dispatcher_UnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // An unhandled exception escaping a dispatcher operation on the UI thread
        // terminates the process (SIGABRT on macOS). This is observed when the Mac
        // sleeps/wakes: shutdown- and startup-time callbacks throw while the app is
        // already closing or not fully initialized. Log and keep the process alive.
        try
        {
            Logging.SaveLog("Dispatcher_UnhandledException", e.Exception);
        }
        catch
        {
            // Ignore logging failures
        }
        e.Handled = true;
    }

    private async void MenuAddServerViaClipboardClick(object? sender, EventArgs e)
    {
        try
        {
            if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: not null })
            {
                AppEvents.AddServerViaClipboardRequested.Publish();
                await Task.Delay(1000);
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("MenuAddServerViaClipboardClick", ex);
        }
    }

    private async void MenuExit_Click(object? sender, EventArgs e)
    {
        if (V2FlashLHost.Current.IsHardKillSwitchArmed)
        {
            NoticeManager.Instance.SendMessageEx("Kill Switch снимается. После закрытия v2FlashL трафик пойдёт через сеть пользователя.");
            await V2FlashLHost.Current.OnAppClosingAsync();
        }
        await AppManager.Instance.AppExitAsync(false);
        AppManager.Instance.Shutdown(true);
    }

    #endregion App Event
}
