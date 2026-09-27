using System.Collections.ObjectModel;
using System.Diagnostics;
using Automaton.Core.Images;
using Automaton.Core.ModelStudio;
using Automaton.Core.Models;
using Automaton.Core.Services;
using Automaton.UI.Models;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Automaton.UI.ViewModels;

/// <summary>
/// The Images page, as the Music page is for songs: whether chats are offered generate_image, the
/// default model, making images by hand, and the library. How images are made (sd-cli, the model
/// folder, each model's settings) is set up on the Models page's Images tab and read from there.
/// </summary>
public partial class ImagesViewModel : ViewModelBase
{
    public static readonly IReadOnlyList<int> SizeChoices = [512, 640, 768, 896, 1024, 1152, 1280, 1536];

    private readonly IConfigService _configService;
    private CancellationTokenSource? _generateCts;
    private bool _loading;

    public ImagesViewModel(IConfigService configService)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        AutomatonDebug.Log("ImagesViewModel: created");
    }

    public ObservableCollection<DiffusionModelEntry> Models { get; } = [];

    public ObservableCollection<GeneratedImageViewModel> Images { get; } = [];

    /// <summary>
    /// The sizes the combo offers. Starts as <see cref="SizeChoices"/> and grows to hold
    /// whatever a model actually wants: Wan's 832x480 is in no round-numbers list, and a
    /// value the combo does not contain shows as an empty box while the real width sits
    /// underneath it, which reads as a broken control.
    /// </summary>
    public ObservableCollection<int> Sizes { get; } = new(SizeChoices);

    public IReadOnlyList<int> CountChoices { get; } = Enumerable.Range(1, ImageRequest.MaxCount).ToList();

    [ObservableProperty]
    private bool _offerToChats;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GenerateCommand))]
    private DiffusionModelEntry? _selectedModel;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GenerateCommand))]
    private string _prompt = string.Empty;

    [ObservableProperty]
    private string _negativePrompt = string.Empty;

    [ObservableProperty]
    private int _width = 1024;

    [ObservableProperty]
    private int _height = 1024;

    [ObservableProperty]
    private int _count = 1;

    /// <summary>
    /// Making a clip rather than a still. Only offered for a model that can, and the
    /// checkbox disappears rather than refusing when another model is picked.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VideoLengthText))]
    private bool _makeVideo;

    /// <summary>
    /// Wan's own length: 81 frames at 16 fps is five seconds, which is what it was
    /// trained for. The model's saved setting is 33 - the stable-diffusion.cpp example -
    /// and that is a choice about how long a demo takes, not about what Wan can do, so the
    /// page asking for a clip asks for the whole five seconds.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VideoLengthText))]
    private int _videoFrames = 81;

    [ObservableProperty]
    private string _seedText = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GenerateCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    private bool _isGenerating;

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    private string _problem = string.Empty;

    [ObservableProperty]
    private string _folder = string.Empty;

    public bool HasProblem => Problem.Length > 0;

    /// <summary>Whether to offer video at all: a Wan model is selected.</summary>
    public bool CanMakeVideo => SelectedModel?.SupportsVideo == true;

    /// <summary>What the frame count comes to in seconds, at Wan's 16 fps.</summary>
    public string VideoLengthText => MakeVideo
        ? $"{ImageGenerationService.VideoFrameCount(VideoFrames) / 16.0:0.#} seconds at 16 fps"
        : string.Empty;

    public bool HasImages => Images.Count > 0;

    partial void OnProblemChanged(string value) => OnPropertyChanged(nameof(HasProblem));

    /// <summary>Reads the settings, the models and the library. Called each time the page is opened.</summary>
    public async Task LoadAsync()
    {
        AutomatonDebug.Log("ImagesViewModel.LoadAsync: Entry");
        _loading = true;
        try
        {
            var config = _configService.LoadOrCreateConfig();
            var images = config.Images ?? new ImagesConfig();
            OfferToChats = images.Enabled;

            var (service, models, library) = await Task.Run(() =>
            {
                var created = ImageGenerationService.Create(images);
                return (created, created.Models(), created.Library.List());
            });

            Problem = service.Problem;
            Folder = service.OutputFolder;
            var keep = SelectedModel?.Key ?? service.DefaultModelKey;
            Models.Clear();
            foreach (var model in models.Where(model => model.IsRunnable))
            {
                Models.Add(model);
            }

            SelectedModel = Models.FirstOrDefault(model => model.Key == keep) ?? Models.FirstOrDefault();
            ShowLibrary(library);
            if (Problem.Length == 0 && Models.Count == 0)
            {
                Problem = "No usable image model was found. Models are set up on the Models page, Images tab.";
            }

            AutomatonDebug.Log($"ImagesViewModel.LoadAsync: Exit - {Models.Count} model(s), {library.Count} image(s), problem='{Problem}'");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ImagesViewModel.LoadAsync: {ex.GetType().Name}: {ex.Message}");
            Problem = $"Could not read the image settings: {ex.Message}";
        }
        finally
        {
            _loading = false;
        }
    }

    partial void OnOfferToChatsChanged(bool value) => Save(images => images.Enabled = value, $"offer to chats {value}");

    partial void OnSelectedModelChanged(DiffusionModelEntry? value)
    {
        if (value == null)
        {
            return;
        }

        // The model's usual size, as the Images tab would use it.
        var settings = DiffusionGenerationConfig.ForFamily(value.Family, value.Model.Name);
        OfferSize(settings.Width);
        OfferSize(settings.Height);
        Width = settings.Width;
        Height = settings.Height;

        if (!CanMakeVideo)
        {
            MakeVideo = false;
        }

        OnPropertyChanged(nameof(CanMakeVideo));
        Save(images => images.DefaultModel = value.Key, $"default model {value.Key}");
    }

    /// <summary>Makes sure the combo can show <paramref name="side"/>, keeping the list in order.</summary>
    private void OfferSize(int side)
    {
        if (side <= 0 || Sizes.Contains(side))
        {
            return;
        }

        var at = 0;
        while (at < Sizes.Count && Sizes[at] < side)
        {
            at++;
        }

        Sizes.Insert(at, side);
    }

    private void Save(Action<ImagesConfig> apply, string what)
    {
        if (_loading)
        {
            return;
        }

        try
        {
            var config = _configService.LoadOrCreateConfig();
            config.Images ??= new ImagesConfig();
            apply(config.Images);
            _configService.SaveConfig(config);
            AutomatonDebug.Log($"ImagesViewModel.Save: {what}");
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ImagesViewModel.Save: {what} failed - {ex.Message}");
            Status = $"Could not save: {ex.Message}";
        }
    }

    private bool CanGenerate() => !IsGenerating && SelectedModel != null && !string.IsNullOrWhiteSpace(Prompt);

    [RelayCommand(CanExecute = nameof(CanGenerate))]
    private async Task Generate()
    {
        var model = SelectedModel;
        if (model == null)
        {
            return;
        }

        AutomatonDebug.Log($"ImagesViewModel.Generate: Entry - {model.Display}, {Width}x{Height}, count={Count}, video={MakeVideo && CanMakeVideo}, frames={VideoFrames}");
        IsGenerating = true;
        Status = $"Starting {model.Display}…";
        _generateCts = new CancellationTokenSource();
        try
        {
            var config = _configService.LoadOrCreateConfig();
            var service = ImageGenerationService.Create(config.Images);
            long? seed = long.TryParse(SeedText.Trim(), out var parsed) && parsed >= 0 ? parsed : null;
            var request = new ImageRequest
            {
                Prompt = Prompt.Trim(),
                NegativePrompt = string.IsNullOrWhiteSpace(NegativePrompt) ? null : NegativePrompt,
                Model = model.Key,
                Width = Width,
                Height = Height,
                Count = Count,
                Seed = seed,
                Video = MakeVideo && CanMakeVideo,
                VideoFrames = MakeVideo ? VideoFrames : null,
                SourceChat = "Images page"
            };

            var result = await Task.Run(() => service.GenerateAsync(
                request,
                progress => Dispatcher.UIThread.Post(() => Status = progress),
                _generateCts.Token));
            Status = request.Video
                ? $"Made a {ImageGenerationService.VideoFrameCount(VideoFrames) / 16.0:0.#} second clip in {result.Elapsed.TotalSeconds:0} s."
                : $"Made {result.Images.Count} image(s) in {result.Elapsed.TotalSeconds:0} s.";
            foreach (var image in result.Images.Reverse())
            {
                Images.Insert(0, Track(new GeneratedImageViewModel(image.FilePath)));
            }

            OnPropertyChanged(nameof(HasImages));
            AutomatonDebug.Log($"ImagesViewModel.Generate: Exit - {result.Images.Count} made");
        }
        catch (OperationCanceledException)
        {
            Status = "Cancelled.";
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogError($"ImagesViewModel.Generate: {ex.GetType().Name}: {ex.Message}");
            Status = ex.Message;
        }
        finally
        {
            IsGenerating = false;
            _generateCts?.Dispose();
            _generateCts = null;
        }
    }

    private bool CanCancel() => IsGenerating;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        AutomatonDebug.Log("ImagesViewModel.Cancel");
        _generateCts?.Cancel();
        Status = "Cancelling…";
    }

    [RelayCommand]
    private Task Refresh() => LoadAsync();

    [RelayCommand]
    private void OpenFolder()
    {
        if (string.IsNullOrWhiteSpace(Folder))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Folder);
            Process.Start(new ProcessStartInfo(Folder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AutomatonDebug.LogWarning($"ImagesViewModel.OpenFolder: {ex.Message}");
        }
    }

    [RelayCommand]
    private void UsePrompt(GeneratedImageViewModel? image)
    {
        if (image == null || string.IsNullOrWhiteSpace(image.Prompt))
        {
            return;
        }

        Prompt = image.Prompt;
        if (image.Image?.Info.Seed > 0)
        {
            SeedText = image.Image.Info.Seed.ToString();
        }
    }

    private void ShowLibrary(IReadOnlyList<LibraryImage> library)
    {
        Images.Clear();
        foreach (var image in library)
        {
            Images.Add(Track(new GeneratedImageViewModel(image.FilePath)));
        }

        OnPropertyChanged(nameof(HasImages));
    }

    private GeneratedImageViewModel Track(GeneratedImageViewModel image)
    {
        image.Deleted += deleted =>
        {
            Images.Remove(deleted);
            OnPropertyChanged(nameof(HasImages));
        };
        image.ReuseRequested += reused => UsePrompt(reused);
        return image;
    }
}
