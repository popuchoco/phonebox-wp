using System;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace PhoneBox.WindowsPhone81
{
    public sealed partial class App : Application
    {
        internal static event EventHandler SecurityStateResetRequested;

        public App()
        {
            InitializeComponent();
            Suspending += OnSuspending;
        }

        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
            Frame rootFrame = Window.Current.Content as Frame;
            if (rootFrame == null)
            {
                rootFrame = new Frame();
                Window.Current.Content = rootFrame;
            }

            if (rootFrame.Content == null && !rootFrame.Navigate(typeof(MainPage), e.Arguments))
                throw new InvalidOperationException("Unable to open the PhoneBox dashboard.");

            Window.Current.Activate();
        }

        private static void OnSuspending(object sender, SuspendingEventArgs e)
        {
            var deferral = e.SuspendingOperation.GetDeferral();
            try
            {
                EventHandler handler = SecurityStateResetRequested;
                if (handler != null) handler(sender, EventArgs.Empty);
            }
            finally
            {
                deferral.Complete();
            }
        }
    }
}
