using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SwissTechKnife.Infrastructure;
using SwissTechKnife.ViewModels;

namespace SwissTechKnife.Views
{
    /// <summary>Confirmation before SwissTechKnife updates itself: release notes, then Cancelar / Atualizar.</summary>
    public partial class HostUpdateDialog : UserControl
    {
        private IInputElement _returnFocus;
        private int _generation;

        public HostUpdateDialog()
        {
            InitializeComponent();
        }

        public void Open()
        {
            _generation++;
            _returnFocus = Keyboard.FocusedElement;
            Visibility = Visibility.Visible;
            Animate(show: true, onDone: null);
            Dispatcher.BeginInvoke(new Action(() => CancelButton.Focus()), System.Windows.Threading.DispatcherPriority.Input);
        }

        public void Close()
        {
            int generation = ++_generation;
            Animate(show: false, onDone: () =>
            {
                if (generation == _generation)
                {
                    Visibility = Visibility.Collapsed;
                }
            });
            if (_returnFocus is UIElement element && element.IsVisible)
            {
                element.Focus();
            }
        }

        private void Animate(bool show, Action onDone) => PopupMotion.Animate(this, Scrim, Card, CardScale, CardMove, show, onDone);

        private void OnScrimClick(object sender, MouseButtonEventArgs e) => (DataContext as HostUpdateViewModel)?.CancelCommand.Execute(null);
    }
}
