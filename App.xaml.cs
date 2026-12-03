using System;
using System.IO;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace MotionLockscreen
{
    public sealed partial class App : Application
    {
        public App()
        {
            this.InitializeComponent();
            this.UnhandledException += OnUnhandledException;
            this.Suspending += OnSuspending;
            Log("App ctor done");
        }

        /// <summary>
        /// Writes to LocalState\crash.log so the crash can be read from outside the container.
        /// </summary>
        internal static void Log(string text)
        {
            try
            {
                var dir = ApplicationData.Current.LocalFolder.Path;
                File.AppendAllText(
                    Path.Combine(dir, "crash.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + "  " + text + Environment.NewLine);
            }
            catch
            {
            }
        }

        private void OnUnhandledException(object sender, Windows.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            Log("UNHANDLED: " + e.Message + Environment.NewLine + e.Exception);
            e.Handled = true;
        }

        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
            Log("OnLaunched kind=" + e.Kind);
            SafeShowPage();
        }

        protected override void OnActivated(IActivatedEventArgs args)
        {
            Log("OnActivated kind=" + args.Kind);
            if (args.Kind == ActivationKind.LockScreen)
            {
                SafeShowPage();
                return;
            }

            base.OnActivated(args);
        }

        private static void SafeShowPage()
        {
            try
            {
                Log("ShowPage: window=" + (Window.Current == null ? "null" : "ok"));
                ShowPage();
                Log("ShowPage: done");
            }
            catch (Exception ex)
            {
                Log("ShowPage: THREW " + ex);
            }
        }

        private static void ShowPage()
        {
            Frame rootFrame = Window.Current.Content as Frame;
            if (rootFrame == null)
            {
                rootFrame = new Frame();
                Window.Current.Content = rootFrame;
                Log("ShowPage: created Frame");
            }

            if (rootFrame.Content == null)
            {
                bool navigated = rootFrame.Navigate(typeof(MainPage));
                Log("ShowPage: Navigate returned " + navigated);
            }

            Window.Current.Activate();
            Log("ShowPage: Activate done");
        }

        private void OnSuspending(object sender, SuspendingEventArgs e)
        {
            Log("Suspending");
        }
    }
}
