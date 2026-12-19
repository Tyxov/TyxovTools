using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using TyxovTools.Models;
using TyxovTools.Services;

namespace TyxovTools.ViewModels;

/// <summary>
/// System Optimizer — lists the programs Windows launches at sign-in and lets the
/// user enable or disable them. Discovery is read-only. Every change is confirmed,
/// backed up (so it can be undone here) and logged.
/// </summary>
public class OptimizerViewModel : BaseViewModel
{
    private readonly StartupManagerService _startup;

    public OptimizerViewModel() : this(new StartupManagerService()) { }

    public OptimizerViewModel(StartupManagerService startup)
    {
        _startup = startup;

        RefreshCommand = new RelayCommand<object>(_ => _ = LoadAsync(), _ => !IsBusy);
        ToggleCommand  = new RelayCommand<object>(o => _ = ToggleAsync(o as StartupEntry),
                                                  o => !IsBusy && o is StartupEntry);

        if (SettingsService.Current.AutoScanEnabled("Optimizer"))
            _ = LoadAsync();
        else
            StatusMessage = "Automatic scan is off — press Refresh to list startup items.";
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Elevation
    // ═════════════════════════════════════════════════════════════════════════

    public bool   IsElevated    => StartupManagerService.IsElevated;
    public string ElevationText => IsElevated ? "Administrator" : "Standard user";

    // ═════════════════════════════════════════════════════════════════════════
    // Items
    // ═════════════════════════════════════════════════════════════════════════

    public ObservableCollection<StartupEntry> StartupItems { get; } = new();

    public bool HasItems => StartupItems.Count > 0;

    private string _summary = "Preparing to scan…";
    public string Summary
    {
        get => _summary;
        private set => SetField(ref _summary, value);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Status
    // ═════════════════════════════════════════════════════════════════════════

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set => SetField(ref _isBusy, value);
    }

    private string _statusMessage = "Loading…";
    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    private bool _hasError;
    public bool HasError
    {
        get => _hasError;
        private set => SetField(ref _hasError, value);
    }

    private string _errorMessage = string.Empty;
    public string ErrorMessage
    {
        get => _errorMessage;
        private set => SetField(ref _errorMessage, value);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Commands
    // ═════════════════════════════════════════════════════════════════════════

    public ICommand RefreshCommand { get; }
    public ICommand ToggleCommand  { get; }

    // ═════════════════════════════════════════════════════════════════════════
    // Behaviour
    // ═════════════════════════════════════════════════════════════════════════

    private async Task LoadAsync()
    {
        IsBusy        = true;
        HasError      = false;
        StatusMessage = "Scanning startup items…";

        try
        {
            var items = await Task.Run(_startup.Discover);

            StartupItems.Clear();
            foreach (var item in items)
                StartupItems.Add(item);

            int enabled  = items.Count(i => i.Enabled);
            int disabled = items.Count - enabled;

            Summary = items.Count == 0
                ? "No startup items were found."
                : $"{items.Count} startup item(s)  ·  {enabled} enabled  ·  {disabled} disabled here";

            StatusMessage = "Startup items loaded. Nothing has been changed.";
        }
        catch (Exception ex)
        {
            HasError      = true;
            ErrorMessage  = ex.Message;
            StatusMessage = "Could not read the startup items.";
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(HasItems));
        }
    }

    private async Task ToggleAsync(StartupEntry? entry)
    {
        if (entry is null) return;

        bool target = !entry.Enabled;

        if (!target && entry.RequiresAdmin && !IsElevated)
        {
            HasError      = true;
            ErrorMessage  = "Changing an all-users startup item requires running Tyxov Tools as administrator.";
            StatusMessage = "Change refused.";
            return;
        }

        bool confirmed = MessageBox.Show(
            target
                ? $"Re-enable \"{entry.Name}\" so it runs again the next time you sign in?\n\n" +
                  $"Source: {entry.Source}"
                : $"Disable \"{entry.Name}\" so it no longer runs at sign-in?\n\n" +
                  $"Source:  {entry.Source}\n" +
                  $"Command: {entry.Command}\n\n" +
                  "It is saved to a backup file and can be re-enabled from this screen.",
            target ? "Enable startup item?" : "Disable startup item?",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

        if (!confirmed)
        {
            StatusMessage = "Change cancelled. Nothing was modified.";
            return;
        }

        IsBusy        = true;
        HasError      = false;
        StatusMessage = target ? $"Enabling \"{entry.Name}\"…" : $"Disabling \"{entry.Name}\"…";

        try
        {
            string error = string.Empty;
            bool ok = await Task.Run(() => _startup.SetEnabled(entry, target, out error));

            if (ok)
            {
                await LoadAsync();
                StatusMessage = $"\"{entry.Name}\" was {(target ? "enabled" : "disabled")}.";
            }
            else
            {
                HasError      = true;
                ErrorMessage  = string.IsNullOrWhiteSpace(error) ? "The change could not be applied." : error;
                StatusMessage = "Change failed.";
            }
        }
        catch (Exception ex)
        {
            HasError      = true;
            ErrorMessage  = ex.Message;
            StatusMessage = "Change failed.";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
