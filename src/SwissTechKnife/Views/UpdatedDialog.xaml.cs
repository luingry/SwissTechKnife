using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SwissTechKnife.Infrastructure;
using SwissTechKnife.ViewModels;

namespace SwissTechKnife.Views
{
    /// <summary>What changed in an update that installed on its own. The card keeps its text while it fades out.</summary>
    public partial class UpdatedDialog : UserControl
    {
        private IInputElement _returnFocus;
        private int _generation;

        public UpdatedDialog()
        {
            InitializeComponent();
        }

        public void Open(UpdatedNotice notice)
        {
            _generation++;
            Card.DataContext = notice;
            _returnFocus = Keyboard.FocusedElement;
            Visibility = Visibility.Visible;
            PopupMotion.Animate(this, Scrim, Card, CardScale, CardMove, show: true);
            Dispatcher.BeginInvoke(new Action(() => CloseButton.Focus()), DispatcherPriority.Input);
        }

        public void Close()
        {
            int generation = ++_generation;
            PopupMotion.Animate(this, Scrim, Card, CardScale, CardMove, show: false, onDone: () =>
            {
                if (generation == _generation)
                {
                    Visibility = Visibility.Collapsed;
                    Card.DataContext = null;
                }
            });
            if (_returnFocus is UIElement element && element.IsVisible)
            {
                element.Focus();
            }
        }

        private void OnScrimClick(object sender, MouseButtonEventArgs e) => (Window.GetWindow(this)?.DataContext as ShellViewModel)?.CloseUpdatedCommand.Execute(null);
    }
}
