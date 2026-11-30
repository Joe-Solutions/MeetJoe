using CommunityToolkit.Mvvm.Input;

namespace MeetJoe.App.ViewModels;

/// <summary>Compact-shell overflow: Workspaces, Files, Music, Settings.</summary>
public partial class MoreHubViewModel : ViewModelBase
{
    public MoreHubViewModel(IReadOnlyList<RailItemViewModel> items, Action<RailItemViewModel> navigate)
    {
        Items = items;
        NavigateCommand = new RelayCommand<RailItemViewModel>(item =>
        {
            if (item is not null) navigate(item);
        });
    }

    public IReadOnlyList<RailItemViewModel> Items { get; }

    public IRelayCommand NavigateCommand { get; }
}
