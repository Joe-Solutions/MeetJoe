using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MeetJoe.App.ViewModels;

namespace MeetJoe.App.Views;

public partial class MusicView : UserControl
{
    /// <summary>Shell docks the persistent YouTube host into this panel while Music is visible.</summary>
    public static event Action<Panel?>? PlayerSlotChanged;

    private MusicViewModel? _music;
    private bool _attached;

    public MusicView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => BindMusic(DataContext as MusicViewModel);
        AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            NotifyPlayerSlot();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _attached = false;
            PlayerSlotChanged?.Invoke(null);
        };
    }

    private void BindMusic(MusicViewModel? music)
    {
        if (_music is not null)
            _music.PropertyChanged -= OnMusicPropertyChanged;
        _music = music;
        if (_music is not null)
            _music.PropertyChanged += OnMusicPropertyChanged;
        NotifyPlayerSlot();
    }

    private void OnMusicPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MusicViewModel.IsCompact) or nameof(MusicViewModel.HasPlayer))
            NotifyPlayerSlot();
    }

    private void NotifyPlayerSlot()
    {
        if (!_attached)
        {
            PlayerSlotChanged?.Invoke(null);
            return;
        }

        var host = _music?.IsCompact == true ? PlayerHostCompact : PlayerHost;
        PlayerSlotChanged?.Invoke(host);
    }

    private void OnUrlKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (DataContext is MusicViewModel music && music.OpenUrlCommand.CanExecute(null))
        {
            music.OpenUrlCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnRecentDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not ListBox { SelectedItem: MusicRecentItemViewModel item }) return;
        if (DataContext is not MusicViewModel music) return;
        if (music.OpenRecentCommand.CanExecute(item))
            music.OpenRecentCommand.Execute(item);
    }
}
