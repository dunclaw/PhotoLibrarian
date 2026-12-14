// Copyright (c) Duncan Lawler. All Rights Reserved.
using Microsoft.UI.Xaml;
using PhotoLibrarian.Core.Data;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.ML.Services;
using PhotoLibrarian.Services;
using PhotoLibrarian.ViewModels;
using PhotoLibrarian.Views;

namespace PhotoLibrarian;

public partial class App : Application
{
    private Window? _window;

    public static MainViewModel ViewModel { get; private set; } = null!;
    public static FolderPickerService FolderPickerService { get; } =
        new(() => MainWindow);
    public static Task LibraryInitialization { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Global logging control. Set to false to disable debug logging.
    /// </summary>
    public static bool EnableDebugLogging
    {
        get => Diagnostics.DebugLog.EnableLogging;
        set
        {
            Diagnostics.DebugLog.EnableLogging = value;
            Core.Diagnostics.DebugLog.EnableLogging = value;
        }
    }

    public App()
    {
        this.InitializeComponent();
        
        // Enable debug logging by default (set to false to disable)
        EnableDebugLogging = true;
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Set up data directory
        var dataDir = AppDataPaths.Root;
        Directory.CreateDirectory(dataDir);
        Core.Diagnostics.DebugLog.EnableFileLogging(Path.Combine(dataDir, "Logs"));
        Diagnostics.DebugLog.WriteLine(
            $"PhotoLibrarian starting: {typeof(App).Assembly.GetName().Version}, " +
            $"{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}, " +
            $"{Environment.OSVersion.VersionString}");
        var candidates = await Task.Run(() =>
            FileEditRecovery.FindAsync(AppDataPaths.EditHistoryDirectory));
        RecoveryWindow? recoveryWindow = null;
        if (candidates.Count > 0)
        {
            recoveryWindow = new RecoveryWindow();
            _window = recoveryWindow;
            recoveryWindow.Activate();
            if (!await recoveryWindow.ResolveAsync(AppDataPaths.EditHistoryDirectory, candidates))
            {
                recoveryWindow.CloseAfterRecovery();
                Exit();
                return;
            }
        }

        _ = Task.Run(() => new PhotoSharePreparationService().CleanupExpired());
        // Create services
        var db = new CacheDatabase(AppDataPaths.CacheDatabaseFile);
        var imageRepo = new ImageRepository(db);
        var tagRepo = new TagRepository(db);
        var faceRepo = new FaceRepository(db);
        var scanner = new FolderScannerService();
        var metadataReader = new MetadataReaderService();
        var faceMetadataStore = new FaceMetadataStore();
        var indexingService = new LibraryIndexingService(
            db,
            imageRepo,
            tagRepo,
            faceRepo,
            scanner,
            metadataReader,
            faceMetadataStore);
        var backupService = new OriginalBackupService();
        var sessionManager = new OnnxSessionManager();
        var faceDetectionService = new FaceDetectionService(sessionManager);
        var faceEmbeddingService = new FaceEmbeddingService(sessionManager);
        var faceReviewService = new FaceReviewService(
            faceRepo,
            imageRepo,
            new FaceClusteringService(),
            new FaceRecognitionService(),
            faceMetadataStore,
            new RecentPeopleStore());
        var activityGate = new UserActivityGate();
        var autoTagModelManager = new AutoTagModelManager(sessionManager);
        var autoTaggingService = new AutoTaggingService(
            sessionManager,
            autoTagModelManager);
        var selectedPhotoAutoTagReviewProcessor =
            new SelectedPhotoAutoTagReviewProcessor(
                autoTagModelManager,
                autoTaggingService);
        var localFaceModels = new LocalFaceModelProvider(sessionManager);
        var recognitionPipeline = new RecognitionPipeline(
            faceRepo,
            tagRepo,
            localFaceModels,
            faceDetectionService,
            faceEmbeddingService,
            autoTagModelManager,
            autoTaggingService,
            activityGate,
            new WindowsImageDecoder());
        var autoTagBenchmarkProcessor = new AutoTagBenchmarkProcessor(
            autoTagModelManager,
            autoTaggingService);
        var autoTaggingSettingsStore = new AutoTaggingSettingsStore();

        // Note: ThumbnailRepository removed - we use Windows thumbnail cache instead
        ViewModel = new MainViewModel(
            db,
            imageRepo,
            tagRepo,
            faceRepo,
            scanner,
            metadataReader,
            indexingService,
            backupService,
            recognitionPipeline,
            faceReviewService,
            sessionManager,
            autoTaggingSettingsStore,
            autoTagModelManager,
            autoTagBenchmarkProcessor,
            selectedPhotoAutoTagReviewProcessor,
            activityGate,
            photoFuseFaces: new FaceLibraryProcessor(faceRepo, localFaceModels, faceDetectionService, faceEmbeddingService),
            faceModelSetup: new FaceModelProvider(localFaceModels));

        _window = new MainWindow();
        LibraryInitialization = ViewModel.InitializeAsync();
        _window.Activate();
        recoveryWindow?.CloseAfterRecovery();

        await LibraryInitialization;
    }

    public static new App Current => (App)Application.Current;
    public static Window? MainWindow => Application.Current is App app ? app._window : null;
}
