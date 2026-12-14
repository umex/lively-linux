using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace lively.Views.Pages
{
    /// <summary>The Settings page; its DataContext is the <see cref="SettingsViewModel"/>.</summary>
    public partial class SettingsPage : UserControl
    {
        public SettingsPage()
        {
            InitializeComponent();
            if (!Design.IsDesignMode)
            {
                DataContext = App.Services.GetRequiredService<SettingsViewModel>();
            }
        }
    }
}
