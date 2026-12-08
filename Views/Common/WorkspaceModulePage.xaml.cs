using KoAkademyDesktop.Core.Context;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace KoAkademyDesktop.Views.Common;

public sealed record WorkspaceModuleDescriptor(
    string Title,
    string Description,
    string Glyph);

public sealed partial class WorkspaceModulePage : Page
{
    private readonly AppSessionContext _session;

    public WorkspaceModulePage()
    {
        InitializeComponent();
        _session = App.Services.GetRequiredService<AppSessionContext>();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        if (e.Parameter is WorkspaceModuleDescriptor descriptor)
        {
            ModuleTitleText.Text = descriptor.Title;
            ModuleDescriptionText.Text = descriptor.Description;
            ModuleGlyph.Glyph = descriptor.Glyph;
        }

        ContextSummaryText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";
    }

    private void ReturnOverviewButton_Click(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.NavigateToTag("overview");
    }
}
