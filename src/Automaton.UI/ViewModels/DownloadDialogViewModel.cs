using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Automaton.UI.Services;

namespace Automaton.UI.ViewModels;

/// <summary>
/// ViewModel for the model download dialog
/// </summary>
public partial class DownloadDialogViewModel : ObservableObject
{
    private readonly ModelDownloadService _downloadService;
    
    [ObservableProperty]
    private string _providerName = "";
    
    [ObservableProperty]
    private string _downloadUrl = "";
    
    [ObservableProperty]
    private string _modelSize = "";
    
    public ModelDownloadService DownloadService => _downloadService;
    
    public bool IsDownloading => _downloadService.IsDownloading;
    public double Progress => _downloadService.Progress;
    public string StatusText => _downloadService.StatusText;
    public string ProgressDisplay => _downloadService.ProgressDisplay;
    public bool DownloadComplete => _downloadService.DownloadComplete;
    public string? ErrorMessage => _downloadService.ErrorMessage;
    public string DownloadPath => _downloadService.DownloadPath;
    
    public event EventHandler? DownloadCompleted;
    public event EventHandler? CloseRequested;
    
    public DownloadDialogViewModel(ModelDownloadService downloadService)
    {
        _downloadService = downloadService;
        
        // Subscribe to property changes to propagate to dialog
        _downloadService.PropertyChanged += (s, e) =>
        {
            OnPropertyChanged(nameof(IsDownloading));
            OnPropertyChanged(nameof(Progress));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(ProgressDisplay));
            OnPropertyChanged(nameof(DownloadComplete));
            OnPropertyChanged(nameof(ErrorMessage));
            OnPropertyChanged(nameof(DownloadPath));
            
            if (e.PropertyName == nameof(ModelDownloadService.DownloadComplete) && _downloadService.DownloadComplete)
            {
                DownloadCompleted?.Invoke(this, EventArgs.Empty);
            }
        };
    }
    
    public void Initialize(Services.SpeechToTextProviderInfo provider)
    {
        ProviderName = provider.Name;
        DownloadUrl = provider.ModelDownloadUrl ?? "N/A";
        ModelSize = provider.ModelSizeDisplay;
    }
    
    [RelayCommand]
    private void Cancel()
    {
        _downloadService.CancelDownload();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }
    
    [RelayCommand]
    private void Close()
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }
}
