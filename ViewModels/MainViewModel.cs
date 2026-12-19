using System.Windows.Input;
using TyxovTools.Services;

namespace TyxovTools.ViewModels;

public class MainViewModel : BaseViewModel
{
    private string _currentPage = SettingsService.Current.StartPage;

    public string CurrentPage
    {
        get => _currentPage;
        set => SetField(ref _currentPage, value);
    }

    public ICommand NavigateCommand { get; }

    public MainViewModel()
    {
        NavigateCommand = new RelayCommand<string>(page =>
        {
            if (!string.IsNullOrWhiteSpace(page))
                CurrentPage = page;
        });
    }
}

// ── Minimal RelayCommand ────────────────────────────────────────────────────
public class RelayCommand<T> : ICommand
{
    private readonly Action<T?> _execute;
    private readonly Func<T?, bool>? _canExecute;

    public RelayCommand(Action<T?> execute, Func<T?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) =>
        _canExecute == null || _canExecute(parameter is T t ? t : default);

    public void Execute(object? parameter) =>
        _execute(parameter is T t ? t : default);
}
