using System.Collections.ObjectModel;
using ZapretManager.Infrastructure;
using ZapretManager.Services;

namespace ZapretManager.ViewModels;

public sealed partial class MainViewModel
{
    private readonly ActiveFakesService _activeFakesService = new();
    private string? _selectedDiscordFake;
    private string? _selectedGameFake;
    private string _activeFakesStatus = "Выберите установленный zapret.";

    public ObservableCollection<string> ActiveFakeCandidates { get; } = [];
    public string? SelectedDiscordFake
    {
        get => _selectedDiscordFake;
        set { SetProperty(ref _selectedDiscordFake, value); ApplyActiveFakesCommand?.NotifyCanExecuteChanged(); }
    }
    public string? SelectedGameFake
    {
        get => _selectedGameFake;
        set { SetProperty(ref _selectedGameFake, value); ApplyActiveFakesCommand?.NotifyCanExecuteChanged(); }
    }
    public string ActiveFakesStatus
    {
        get => _activeFakesStatus;
        set => SetProperty(ref _activeFakesStatus, value);
    }
    public AsyncRelayCommand ApplyActiveFakesCommand { get; private set; } = null!;
    public AsyncRelayCommand RestoreActiveFakesCommand { get; private set; } = null!;

    private void InitializeActiveFakes()
    {
        ApplyActiveFakesCommand = new AsyncRelayCommand(() => ChangeActiveFakesAsync(false),
            () => _installation is not null && !IsBusy && !IsProbeRunning &&
                (SelectedDiscordFake is not null || SelectedGameFake is not null));
        RestoreActiveFakesCommand = new AsyncRelayCommand(() => ChangeActiveFakesAsync(true),
            () => _installation is not null && !IsBusy && !IsProbeRunning);
    }

    private void RefreshActiveFakes()
    {
        ActiveFakeCandidates.Clear();
        SelectedDiscordFake = null;
        SelectedGameFake = null;
        if (_installation is null)
        {
            ActiveFakesStatus = "Выберите установленный zapret.";
            return;
        }
        try
        {
            foreach (var name in _activeFakesService.GetCandidates(_installation.RootPath)) ActiveFakeCandidates.Add(name);
            SelectedDiscordFake = _activeFakesService.Detect(_installation.RootPath, ActiveFakesService.Discord);
            SelectedGameFake = _activeFakesService.Detect(_installation.RootPath, ActiveFakesService.Game);
            ActiveFakesStatus = SelectedDiscordFake is null || SelectedGameFake is null
                ? "Пустое поле: текущий fake неизвестен или отсутствует. Выберите файл для замены."
                : "Текущие файлы определены по SHA-256.";
        }
        catch (Exception ex) { ActiveFakesStatus = "Не удалось прочитать фейки: " + ex.Message; }
    }

    private async Task ChangeActiveFakesAsync(bool restore)
    {
        var installation = _installation;
        if (installation is null) return;
        var discord = SelectedDiscordFake;
        var game = SelectedGameFake;
        var success = await RunBusyAsync(async () =>
        {
            try
            {
                await new UpstreamDefaultsService().EnsureAsync(installation.RootPath, installation.Version);
                if (restore) _activeFakesService.RestoreDefaults(installation.RootPath);
                else _activeFakesService.ApplySelection(installation.RootPath, discord, game);
            }
            finally { RefreshActiveFakes(); }
        });
        if (success) await RestartActiveRuntimeAfterListChangeAsync("Активные фейки обновлены.");
    }
}
