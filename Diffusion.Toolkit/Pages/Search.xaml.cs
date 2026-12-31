using Diffusion.Civitai.Models;
using Diffusion.Common;
using System.Text.Json;
using Diffusion.Common.Query;
using Diffusion.Database;
using Diffusion.Database.Models;
using Diffusion.IO;
using Diffusion.Toolkit.Behaviors;
using Diffusion.Toolkit.Classes;
using Diffusion.Toolkit.Common;
using Diffusion.Toolkit.Configuration;
using Diffusion.Toolkit.Controls;
using Diffusion.Toolkit.Localization;
using Diffusion.Toolkit.Models;
using Diffusion.Toolkit.Services;
using Diffusion.Video;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Diffusion.ComfyUI;
using WPFLocalizeExtension.Engine;
using XmpCore.Impl;
using Metadata = Diffusion.IO.Metadata;
using Model = Diffusion.Common.Model;
using SearchView = Diffusion.Common.SearchView;

namespace Diffusion.Toolkit.Pages
{
    public enum CursorPosition
    {
        Unspecified,
        Start,
        End
    }


    public class ReloadOptions
    {
        public bool Focus { get; set; }
        public Action? OnCompleted { get; set; }
        public CursorPosition CursorPosition { get; set; }
        public bool IsEmpty { get; set; }

        /// <summary>
        /// Image to select once the page has loaded, when it is not simply the one already
        /// selected - going back to a saved position, say. Zero keeps the current selection.
        /// </summary>
        public int SelectImageId { get; set; }
    }

    public class ModeSettings
    {
        public ModeSettings()
        {
            History = new List<string?>();
        }

        public string LastQuery { get; set; }
        public List<string?> History { get; set; }
        public string Name { get; set; }
        public ViewMode ViewMode { get; set; }
        public string Key { get; set; }
    }

    public abstract class NavigationPage : Page
    {
        protected string NavigationPath;
        protected NavigationPage(string path)
        {
            NavigationPath = path;
            ServiceLocator.NavigatorService.RegisterRoute(path, this);
            ServiceLocator.NavigatorService.OnNavigate += NavigatorServiceOnOnNavigate;
        }

        private void NavigatorServiceOnOnNavigate(object? sender, NavigateEventArgs e)
        {
            Navigate(e);
        }

        protected virtual void Navigate(NavigateEventArgs navigate)
        {

        }
    }

    public partial class Search : NavigationPage
    {
        const string RootFolders = "Root Folders";

        private readonly SearchModel _model;
        private Dictionary<string, ModeSettings> _modeSettings = new Dictionary<string, ModeSettings>();

        private ModeSettings _currentModeSettings;

        /// <summary>
        /// The order the Random view is in. Only a manual refresh changes it, so paging, background
        /// refreshes and leaving the view and coming back all keep the same shuffle.
        /// </summary>
        private int _shuffleSeed = Random.Shared.Next();

        /// <summary>
        /// Where the Random view was left, to go back to on returning to it.
        /// </summary>
        private (int Page, int ImageId)? _randomPosition;

        /// <summary>
        /// The view whose results are on screen, which lags behind the current one while a search
        /// is running.
        /// </summary>
        private string? _loadedMode;

        private ICollection<Model>? _modelLookup;

        /// <summary>
        /// This and its next page counterpart were left unimplemented, as were the service methods
        /// that raise them, so nothing could turn a page but the pager buttons and the arrow keys.
        /// </summary>
        private void ThumbnailNavigationServiceOnPreviousPage(object? sender, EventArgs e)
        {
            ThumbnailListView.GoPrevPage(null);
        }

        private void ThumbnailNavigationServiceOnNextPage(object? sender, EventArgs e)
        {
            ThumbnailListView.GoNextPage(null);
        }

        private void ThumbnailNavigationServiceOnPrevious(object? sender, EventArgs e)
        {
            StartNavigateCursor();
            NavigateCursorPrevious();
            EndNavigateCursor();
        }

        private void ThumbnailNavigationServiceOnNext(object? sender, EventArgs e)
        {
            StartNavigateCursor();
            NavigateCursorNext();
            EndNavigateCursor();
        }


        private Random r = new Random();
        private readonly string[] _searchHints = File.ReadAllLines("hints.txt").Where(s => !string.IsNullOrEmpty(s.Trim())).ToArray();

        private void GetRandomHint()
        {
            var randomHint = _searchHints[r.Next(_searchHints.Length)];
            _model.SearchHint = $"Search for {randomHint}";
        }

        private Regex _gridLengthRegex = new Regex("Auto|(?<value>\\d+(?:\\.\\d+)?)(?<star>\\*)?");

        public GridLength GetGridLength(string? value)
        {
            if (string.IsNullOrEmpty(value)) return new GridLength(1, GridUnitType.Star);

            if (value == "*") return new GridLength(1, GridUnitType.Star);

            var match = _gridLengthRegex.Match(value);

            if (match.Groups[0].Value == "Auto")
            {
                return new GridLength();
            }
            else if (match.Groups["star"].Success)
            {
                return new GridLength(double.Parse(match.Groups["value"].Value, CultureInfo.InvariantCulture), GridUnitType.Star);
            }
            else
            {
                return new GridLength(double.Parse(match.Groups["value"].Value, CultureInfo.InvariantCulture), GridUnitType.Pixel);
            }
        }

        public Action OnPopout
        {
            set
            {
                PreviewPane.OnPopout = value;
            }
        }

        protected override void Navigate(NavigateEventArgs navigate)
        {
            base.Navigate(navigate);

            if (navigate.TargetUri.Path.ToLower() == "search")
            {
                var fragment = navigate.TargetUri.Fragment;

                if (!string.IsNullOrEmpty(fragment))
                {
                    SetView(fragment.ToLower());
                }
                else
                {
                    SetView("images");
                }

                // Startup navigates here early so the progress overlay is visible. The album,
                // model and tag collections a search reads aren't populated yet, so wait.
                if (ServiceLocator.MainModel.IsLoadingLibrary) return;

                // Coming back from Settings, Prompts or Models during a review puts the review
                // back rather than searching afresh, which is what would lose the user's place
                var review = ServiceLocator.ExtendedSettings.ReviewSession;

                if (ServiceLocator.MainModel.IsReviewing && review != null)
                {
                    ApplyReview(review);
                    return;
                }

                if (IsRandomView && _randomPosition is { } position)
                {
                    SearchImages(null, true, position.Page, position.ImageId);
                    return;
                }

                SearchImages(null);
            }

        }

        public Search() : base("search")
        {
            InitializeComponent();

            ServiceLocator.ThumbnailNavigationService.Next += ThumbnailNavigationServiceOnNext;
            ServiceLocator.ThumbnailNavigationService.Previous += ThumbnailNavigationServiceOnPrevious;
            ServiceLocator.ThumbnailNavigationService.NextPage += ThumbnailNavigationServiceOnNextPage;
            ServiceLocator.ThumbnailNavigationService.PreviousPage += ThumbnailNavigationServiceOnPreviousPage;

            var _settings = ServiceLocator.Settings;

            if (_settings.MainGridWidth != null)
            {
                MainGrid.ColumnDefinitions[0].Width = GetGridLength(_settings.MainGridWidth);
                MainGrid.ColumnDefinitions[2].Width = GetGridLength(_settings.MainGridWidth2);
            }

            if (_settings.NavigationThumbnailGridWidth != null)
            {
                NavigationThumbnailGrid.ColumnDefinitions[0].Width = GetGridLength(_settings.NavigationThumbnailGridWidth);
                NavigationThumbnailGrid.ColumnDefinitions[2].Width = GetGridLength(_settings.NavigationThumbnailGridWidth2);
            }

            if (_settings.PreviewGridHeight != null)
            {
                PreviewGrid.RowDefinitions[0].Height = GetGridLength(_settings.PreviewGridHeight);
                PreviewGrid.RowDefinitions[2].Height = GetGridLength(_settings.PreviewGridHeight2);
            }

            var widthDescriptor = DependencyPropertyDescriptor.FromProperty(ColumnDefinition.WidthProperty, typeof(ItemsControl));
            widthDescriptor.AddValueChanged(MainGrid.ColumnDefinitions[0], WidthChanged);
            widthDescriptor.AddValueChanged(MainGrid.ColumnDefinitions[2], WidthChanged2);

            var navThumbWidthDescriptor = DependencyPropertyDescriptor.FromProperty(ColumnDefinition.WidthProperty, typeof(ItemsControl));
            navThumbWidthDescriptor.AddValueChanged(NavigationThumbnailGrid.ColumnDefinitions[0], NavThumbWidthChanged);
            navThumbWidthDescriptor.AddValueChanged(NavigationThumbnailGrid.ColumnDefinitions[2], NavThumbWidthChanged2);

            var heightDescriptor = DependencyPropertyDescriptor.FromProperty(RowDefinition.HeightProperty, typeof(ItemsControl));
            heightDescriptor.AddValueChanged(PreviewGrid.RowDefinitions[0], HeightChanged);
            heightDescriptor.AddValueChanged(PreviewGrid.RowDefinitions[2], HeightChanged2);

            _model = new SearchModel();
            //_model.DataStore = _dataStoreOptions;

            ServiceLocator.SearchModel = _model;

            ServiceLocator.SearchService = new SearchService(_model.Filter, _model.SearchSettings);
            ServiceLocator.SearchService.Search += (obj, args) =>
            {
                SearchImages(null);
            };

            ServiceLocator.SearchService.Refresh += (obj, args) =>
            {
                ReloadMatches(null);
            };

            ServiceLocator.SearchService.OpenFolder += (obj, args) =>
            {
                OpenFolder(args);
            };


            ServiceLocator.SearchService.OpenPath += (obj, args) =>
            {
                OpenPath(args);
            };

            _model.Page = 0;
            _model.Pages = 0;
            _model.TotalFiles = 100;
            _model.Images = new ObservableCollection<ImageEntry>();
            _model.PropertyChanged += ModelOnPropertyChanged;
            _model.SearchCommand = new RelayCommand<object>((o) =>
            {
                _model.IsFilterVisible = false;
                _model.Filter.Clear();
                SearchImages(null);
            });

            _model.Refresh = new RelayCommand<object>((o) =>
            {
                Refresh();
            });

            _model.CurrentImage.ToggleParameters = new RelayCommand<object>((o) => ToggleInfo());
            _model.CurrentImage.ToggleSideParameters = new RelayCommand<object>((o) => ToggleSideInfo());
            _model.CopyFiles = new RelayCommand<object>((o) => CopyFiles(ThumbnailListView.SelectedImages));

            ThumbnailListView.CopyFiles = CopyFiles;


            _model.FocusSearch = new RelayCommand<object>((o) => SearchTermTextBox.Focus());
            _model.ShowDropDown = new RelayCommand<object>((o) => SearchTermTextBox.IsDropDownOpen = true);
            _model.HideDropDown = new RelayCommand<object>((o) => SearchTermTextBox.IsDropDownOpen = false);

            _model.ShowFilter = new RelayCommand<object>((o) => ShowFilter());
            _model.ShowSearchHelp = new RelayCommand<object>((o) => OpenSearchHelp());
            _model.ShowSearchSettings = new RelayCommand<object>((o) => OpenSearchSettings());
            _model.HideFilter = new RelayCommand<object>((o) => _model.IsFilterVisible = false);
            _model.ClearSearch = new RelayCommand<object>((o) => ClearQueryFilter());

            var settings = ServiceLocator.Settings;

            _model.SearchSettings.SearchNodes = settings.SearchNodes;
            _model.SearchSettings.SearchAllProperties = settings.SearchAllProperties;
            _model.SearchSettings.SearchRawData = settings.SearchRawData;

            _model.SearchSettings.IncludeNodeProperties = string.Join("\n", settings.IncludeNodeProperties);
            _model.SearchSettings.PropertyChanged += (sender, args) =>
            {
                switch (args.PropertyName)
                {
                    case nameof(SearchSettings.SearchNodes):
                        settings.SearchNodes = _model.SearchSettings.SearchNodes;
                        break;
                    case nameof(SearchSettings.SearchAllProperties):
                        settings.SearchNodes = _model.SearchSettings.SearchAllProperties;
                        break;
                    case nameof(SearchSettings.SearchRawData):
                        settings.SearchNodes = _model.SearchSettings.SearchRawData;
                        break;
                    case nameof(SearchSettings.IncludeNodeProperties):
                        settings.IncludeNodeProperties = _model.SearchSettings.GetNodePropertiesList().ToList();
                        break;
                }
            };

            _model.FilterCommand = new RelayCommand<object>((o) =>
            {
                _model.IsFilterVisible = false;
                _model.SearchText = "";
                ServiceLocator.MainModel.QueryText = "";
                SearchImages(null);
            });

            _model.ClearCommand = new RelayCommand<object>((o) =>
            {
                _model.Filter.Clear();

            });

            _model.ToggleTypeFilterCommand = new RelayCommand<string>(ToggleTypeFilter);

            _model.OpenCommand = new RelayCommand<object>(async (o) =>
            {
                if (_currentModeSettings.ViewMode == ViewMode.Folder &&
                    (_model.SelectedImageEntry.EntryType is EntryType.Folder or EntryType.RootFolder))
                {
                    _model.FolderPath = _model.SelectedImageEntry.Path;

                    await ExpandToPath(_model.FolderPath);

                    SearchImages(null);
                }
                else
                {
                    OpenImage(null);
                }
            });

            _model.GoHome = new RelayCommand<object>((o) =>
            {
                OpenFolder(FolderViewModel.Home);
            });

            _model.GoUp = new RelayCommand<object>((o) =>
            {
                ServiceLocator.FolderService.NavigateToParentFolder();
            });

            _model.PageChangedCommand = new RelayCommand<PageChangedEventArgs>((o) =>
            {
                ReloadMatches(new ReloadOptions() { Focus = true, CursorPosition = o.CursorPosition, OnCompleted = o.OnCompleted });

                // Working through the pages is the progress a review is tracking
                SaveReviewProgress();
            });

            void PopulateViews()
            {
                _modeSettings = new Dictionary<string, ModeSettings>()
                {
                    { "images", new ModeSettings() { Key = "images", Name = GetLocalizedText("Search.Diffusions"), ViewMode = ViewMode.Search } },
                    //{ "models", new ModeSettings() { Name = GetLocalizedText("Search.Models"), ViewMode = ViewMode.Model } },
                    { "folders", new ModeSettings() { Key = "folders", Name = GetLocalizedText("Search.Folders"), ViewMode = ViewMode.Folder  } },
                    // { "albums", new ModeSettings() { Name = GetLocalizedText("Search.Albums"), ViewMode = ViewMode.Album } },
                    { "favorites", new ModeSettings() { Key = "favorites", Name = GetLocalizedText("Search.Favorites"), ViewMode = ViewMode.Search } },
                    { "random", new ModeSettings() { Key = "random", Name = GetLocalizedText("Search.SortBy.Random"), ViewMode = ViewMode.Search } },
                    { "deleted", new ModeSettings() { Key = "deleted", Name = GetLocalizedText("Search.ForDeletion"), ViewMode = ViewMode.Search } },
                };
            }


            void PopulateSortOptions()
            {
                _model.SortOptions = new List<OptionValue>()
                {
                    new(GetLocalizedText("Search.SortBy.DateCreated"), "Date Created"),
                    new(GetLocalizedText("Search.SortBy.DateModified"), "Date Modified"),
                    new(GetLocalizedText("Search.SortBy.Rating"), "Rating"),
                    new(GetLocalizedText("Search.SortBy.LastViewed"), "Last Viewed"),
                    new(GetLocalizedText("Search.SortBy.LastUpdated"), "Last Updated"),
                    new(GetLocalizedText("Search.SortBy.AestheticScore"), "Aesthetic Score"),
                    new(GetLocalizedText("Search.SortBy.Name"), "Name"),
                    new(GetLocalizedText("Search.SortBy.Prompt"), "Prompt"),
                    new(GetLocalizedText("Search.SortBy.Random"), "Random"),
                    new(GetLocalizedText("Search.SortBy.FileSize"), "File Size"),
                };

                _model.SortOrderOptions = new List<OptionValue>()
                {
                    new(GetLocalizedText("Search.SortBy.Ascending"), "A-Z"),
                    new(GetLocalizedText("Search.SortBy.Descending"), "Z-A")
                };

            }

            LocalizeDictionary.Instance.PropertyChanged += (sender, args) =>
            {
                PopulateViews();

                var sortBy = _model.SortBy;
                var sortDirection = _model.SortDirection;
                PopulateSortOptions();
                _model.SortBy = sortBy;
                _model.SortDirection = sortDirection;

                SearchImages(null);
                SetView(_model.CurrentMode);
                _model.MainModel.Status = "";
            };

            PopulateViews();
            PopulateSortOptions();

            _model.SortBy = _settings.SortBy;
            _model.SortDirection = _settings.SortDirection;


            _model.MetadataSection.PropertyChanged += (sender, args) =>
            {
                switch (args.PropertyName)
                {
                    case nameof(MetadataSection.PromptState):
                        _settings.MetadataSection.PromptState = _model.MetadataSection.PromptState;
                        break;
                    case nameof(MetadataSection.NegativePromptState):
                        _settings.MetadataSection.NegativePromptState = _model.MetadataSection.NegativePromptState;
                        break;
                    case nameof(MetadataSection.SeedState):
                        _settings.MetadataSection.SeedState = _model.MetadataSection.SeedState;
                        break;
                    case nameof(MetadataSection.SamplerState):
                        _settings.MetadataSection.SamplerState = _model.MetadataSection.SamplerState;
                        break;
                    case nameof(MetadataSection.OthersState):
                        _settings.MetadataSection.OthersState = _model.MetadataSection.OthersState;
                        break;
                    case nameof(MetadataSection.ModelState):
                        _settings.MetadataSection.ModelState = _model.MetadataSection.ModelState;
                        break;
                    case nameof(MetadataSection.PathState):
                        _settings.MetadataSection.PathState = _model.MetadataSection.PathState;
                        break;
                    case nameof(MetadataSection.DateState):
                        _settings.MetadataSection.DateState = _model.MetadataSection.DateState;
                        break;
                    case nameof(MetadataSection.AlbumState):
                        _settings.MetadataSection.AlbumState = _model.MetadataSection.AlbumState;
                        break;
                }
            };

            _model.MetadataSection.PromptState = _settings.MetadataSection.PromptState;
            _model.MetadataSection.NegativePromptState = _settings.MetadataSection.NegativePromptState;
            _model.MetadataSection.SeedState = _settings.MetadataSection.SeedState;
            _model.MetadataSection.SamplerState = _settings.MetadataSection.SamplerState;
            _model.MetadataSection.OthersState = _settings.MetadataSection.OthersState;
            _model.MetadataSection.ModelState = _settings.MetadataSection.ModelState;
            _model.MetadataSection.PathState = _settings.MetadataSection.PathState;
            _model.MetadataSection.DateState = _settings.MetadataSection.DateState;
            _model.MetadataSection.AlbumState = _settings.MetadataSection.AlbumState;


            _model.MainModel.PropertyChanged += (sender, args) =>
            {
                switch (args.PropertyName)
                {
                    case nameof(MainModel.Albums):
                        ServiceLocator.AlbumService.ReloadContextMenus();
                        break;
                }
            };

            _model.MainModel.Settings.NavigationSection.PropertyChanged += (sender, args) =>
            {
                switch (args.PropertyName)
                {
                    case nameof(NavigationSectionSettings.ShowFolders):
                    case nameof(NavigationSectionSettings.ShowModels):
                    case nameof(NavigationSectionSettings.ShowAlbums):
                    case nameof(NavigationSectionSettings.ShowQueries):
                        SetAccordionResizeableState();
                        break;

                    case nameof(NavigationSectionSettings.ShowSection):
                        SetNavigationVisible(_model.MainModel.Settings.NavigationSection.ShowSection);
                        SetAccordionResizeableState();
                        break;
                }
            };

            _model.NavigationSection.PropertyChanged += (sender, args) =>
            {
                switch (args.PropertyName)
                {
                    case nameof(NavigationSection.FolderState):
                        _settings.NavigationSection.FolderState = _model.NavigationSection.FolderState;
                        break;
                    case nameof(NavigationSection.ModelState):
                        _settings.NavigationSection.ModelState = _model.NavigationSection.ModelState;
                        break;
                    case nameof(NavigationSection.AlbumState):
                        _settings.NavigationSection.AlbumState = _model.NavigationSection.AlbumState;
                        break;
                    case nameof(NavigationSection.TagState):
                        _settings.NavigationSection.TagState = _model.NavigationSection.TagState;
                        break;
                    case nameof(NavigationSection.QueryState):
                        _settings.NavigationSection.QueryState = _model.NavigationSection.QueryState;
                        break;

                    case nameof(NavigationSection.FolderHeight):
                        _settings.NavigationSection.FolderHeight = _model.NavigationSection.FolderHeight;
                        break;
                    case nameof(NavigationSection.ModelHeight):
                        _settings.NavigationSection.ModelHeight = _model.NavigationSection.ModelHeight;
                        break;
                    case nameof(NavigationSection.AlbumHeight):
                        _settings.NavigationSection.AlbumHeight = _model.NavigationSection.AlbumHeight;
                        break;
                    case nameof(NavigationSection.QueryHeight):
                        _settings.NavigationSection.QueryHeight = _model.NavigationSection.QueryHeight;
                        break;

                        //case nameof(NavigationSection.ShowFolders):
                        //    _settings.NavigationSection.ShowFolders = _model.NavigationSection.ShowFolders;
                        //    break;
                        //case nameof(NavigationSection.ShowModels):
                        //    _settings.NavigationSection.ShowModels = _model.NavigationSection.ShowModels;
                        //    break;
                        //case nameof(NavigationSection.ShowAlbums):
                        //    _settings.NavigationSection.ShowAlbums = _model.NavigationSection.ShowAlbums;
                        //    break;
                }
            };

            _model.NavigationSection.FolderState = _settings.NavigationSection.FolderState;
            _model.NavigationSection.ModelState = _settings.NavigationSection.ModelState;
            _model.NavigationSection.AlbumState = _settings.NavigationSection.AlbumState;
            _model.NavigationSection.TagState = _settings.NavigationSection.TagState;
            _model.NavigationSection.QueryHeight = _settings.NavigationSection.QueryHeight;

            _model.NavigationSection.FolderHeight = _settings.NavigationSection.FolderHeight;
            _model.NavigationSection.ModelHeight = _settings.NavigationSection.ModelHeight;
            _model.NavigationSection.AlbumHeight = _settings.NavigationSection.AlbumHeight;
            _model.NavigationSection.TagHeight = _settings.NavigationSection.TagHeight;
            _model.NavigationSection.QueryState = _settings.NavigationSection.QueryState;

            _model.TagsMode = _settings.TagsMode;

            //_model.NavigationSection.ShowFolders = _settings.NavigationSection.ShowFolders;
            //_model.NavigationSection.ShowModels = _settings.NavigationSection.ShowModels;
            //_model.NavigationSection.ShowAlbums = _settings.NavigationSection.ShowAlbums;
            this.Loaded += (sender, args) =>
            {
                SetAccordionResizeableState();

                _model.MainModel.IsNavigationAutoHideEnabled = AutoHideEnabled;

                ApplyNavigationLayout();

                // Auto-hide means hidden until asked for, including on the very first frame.
                // Without this the pane starts docked open and only tucks away once the pointer has
                // been over it, which reads as the setting not having taken effect.
                if (AutoHideEnabled && _model.MainModel.Settings is { NavigationSection.ShowSection: true })
                {
                    CollapseNavigationPane();
                }
            };

            SetNavigationVisible(_model.MainModel.Settings.NavigationSection.ShowSection);

            SetView("images");

            DataContext = _model;


            ThumbnailListView.OnExpandToFolder = (entry) =>
            {
                _ = ExpandToPath(Path.GetDirectoryName(entry.Path));
            };

            ServiceLocator.TaggingService.TagUpdated += (sender, arguments) =>
            {
                Update(arguments.Id);
                AdvanceOnTag();
            };

            // Which video fields are shown is a setting, so rebuild the view model when it changes
            ServiceLocator.ExtendedSettings.VideoMetadata.PropertyChanged += (sender, args) => RefreshVideoInfo();


            FilterPopup.Closed += (sender, args) =>
            {
                ThumbnailListView.Focus();
            };

            //PreviewPane.OnNext = Next;
            //PreviewPane.OnPrev = Prev;
            GetRandomHint();
        }

        /// <summary>
        /// True in the Random view, which is always shuffled whatever sort order the others use.
        /// </summary>
        public bool IsRandomView => _currentModeSettings.Key == "random";

        /// <summary>
        /// A refresh the user asked for, which is what reshuffles the Random view. Background
        /// refreshes go through SearchService.RefreshResults and leave the order alone.
        /// </summary>
        public void Refresh()
        {
            if (ServiceLocator.MainModel.IsLoadingLibrary) return;

            if (IsRandomView)
            {
                _shuffleSeed = Random.Shared.Next();
            }

            if (Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl))
            {
                SearchImages(null);
            }
            else if (IsRandomView && _model.Pages > 0)
            {
                // Everything has moved, so there is no place to keep - start the new shuffle
                // from the top
                ThumbnailListView.GoFirstPage(null);
            }
            else
            {
                ReloadMatches(null);
            }
        }

        private void AdvanceOnTag()
        {
            if (ServiceLocator.Settings.AutoAdvance)
            {
                ServiceLocator.ThumbnailNavigationService.MoveNext();
            }
        }

        public void ShowFilter()
        {
            // Locked during a review - the filter is half of what decides which images are in it
            if (_model.MainModel.IsReviewing) return;

            _model.IsFilterVisible = true;
        }


        public void ClearQueryFilter()
        {
            _model.Filter.Clear();
            _currentModeSettings.LastQuery = "";
            SearchTermTextBox.Text = "";
            SearchImages(null);
        }


        private void CopyFiles(IEnumerable<ImageEntry> images)
        {
            StringCollection paths = new StringCollection();
            foreach (var path in images.Select(i => i.Path))
            {
                paths.Add(path);
            }
            Clipboard.SetFileDropList(paths);
        }

        private string GetLocalizedText(string key)
        {
            return (string)JsonLocalizationProvider.Instance.GetLocalizedObject(key, null, CultureInfo.InvariantCulture);
        }

        private void WidthChanged(object? sender, EventArgs e)
        {
            ServiceLocator.Settings.MainGridWidth = MainGrid.ColumnDefinitions[0].Width.ToString();
        }

        private void WidthChanged2(object? sender, EventArgs e)
        {
            ServiceLocator.Settings.MainGridWidth2 = MainGrid.ColumnDefinitions[2].Width.ToString();
        }

        private void NavThumbWidthChanged(object? sender, EventArgs e)
        {
            if (_suppressNavWidthPersist) return;

            ServiceLocator.Settings.NavigationThumbnailGridWidth = NavigationThumbnailGrid.ColumnDefinitions[0].Width.ToString();
        }

        private void NavThumbWidthChanged2(object? sender, EventArgs e)
        {
            if (_suppressNavWidthPersist) return;

            ServiceLocator.Settings.NavigationThumbnailGridWidth2 = NavigationThumbnailGrid.ColumnDefinitions[2].Width.ToString();
        }

        private void HeightChanged(object? sender, EventArgs e)
        {
            ServiceLocator.Settings.PreviewGridHeight = PreviewGrid.RowDefinitions[0].Height.ToString();
        }

        private void HeightChanged2(object? sender, EventArgs e)
        {
            ServiceLocator.Settings.PreviewGridHeight2 = PreviewGrid.RowDefinitions[2].Height.ToString();
        }

        public Action<IList<ImageEntry>> MoveFiles
        {
            get => ThumbnailListView.MoveFiles;
            set => ThumbnailListView.MoveFiles = value;

        }

        //public Action<IList<ImageEntry>> CopyFiles
        //{
        //    get => ThumbnailListView.CopyFiles;
        //    set => ThumbnailListView.CopyFiles = value;
        //}

        public Action<ImageViewModel> OnCurrentImageChange { get; set; }

        public ImageViewModel? CurrentImage => _model.CurrentImage;
        public IEnumerable<ImageEntry> Images => _model.Images;

        public Action<ImageViewModel> OnCurrentImageOpen { get; set; }

        private void OpenImage(object obj)
        {
            OnCurrentImageOpen?.Invoke(_model.CurrentImage);
        }

        public void SearchImages()
        {
            SearchImages(null);
        }

        static T Time<T>(Func<T> action)
        {
            Stopwatch t = new Stopwatch();
            t.Start();
            T result = action();
            t.Stop();
            Debug.WriteLine($"{t.ElapsedMilliseconds}ms");
            return result;
        }

        private (float ScaledSize, string FormattedSize) ToIECPrefix(long size)
        {
            float fsize = size;

            var ssize = $"{fsize:n} B";

            if (fsize > 1073741824)
            {
                fsize /= 1073741824;
                ssize = $"{fsize:n2} GiB";
            }
            else if (fsize > 1048576)
            {
                fsize /= 1048576;
                ssize = $"{fsize:n2} MiB";
            }
            else if (fsize > 1024)
            {
                fsize /= 1024;
                ssize = $"{fsize:n2} KiB";
            }

            return (fsize, ssize);
        }

        public void UpdateResults()
        {
            var text = GetLocalizedText("Search.Results");
            var selectedText = GetLocalizedText("Search.Selection");

            var (fsize, formattedSize) = ToIECPrefix(_model.Size);
            text = text.Replace("{count}", $"{_model.Count:n0}")
                .Replace("{size}", $"{formattedSize}");

            if (ServiceLocator.MainModel.SelectedImages != null && ServiceLocator.MainModel.SelectedImages.Count > 1)
            {
                text = text + " | " + selectedText.Replace("{count}", $"{ServiceLocator.MainModel.SelectedImages.Count:n0}");
            }

            _model.Results = text;
        }

        /// <summary>
        /// True when the sidebar folder tree filters the current results rather than navigating.
        /// The folder view navigates into a folder instead, so it is excluded.
        /// </summary>
        private bool IsFolderFilterView => _currentModeSettings.Key != "folders";

        /// <summary>
        /// Paths of the folders selected in the sidebar, or null when nothing is selected and the
        /// whole library should be shown.
        /// </summary>
        private IReadOnlyCollection<string>? GetSelectedFolderFilter()
        {
            if (!IsFolderFilterView) return null;

            var paths = ServiceLocator.FolderService.SelectedFolders
                .Where(d => d is { IsUnavailable: false, IsHome: false } && !string.IsNullOrEmpty(d.Path))
                .Select(d => d.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return paths.Count == 0 ? null : paths;
        }

        /// <param name="startPage">
        /// Page to land on rather than the first. Resuming a review needs this: the page is settled
        /// here, inside a continuation, so a caller cannot usefully set it afterwards.
        /// </param>
        public void SearchImages(QueryOptions? queryOptions, bool focus = false, int startPage = 1, int selectImageId = 0)
        {
            if (!ServiceLocator.FolderService.RootFolders.Any())
            {
                _model.HasNoImagePaths = true;
                //MessageBox.Show(GetLocalizedText("Messages.Errors.NoImagePaths"), GetLocalizedText("Messages.Captions.Error"),
                //    MessageBoxButton.OK, MessageBoxImage.Warning);
                ClearResults();
                return;
            }

            _model.HasNoImagePaths = false;

            try
            {
                Dispatcher.Invoke(() =>
                {
                    _model.IsBusy = true;
                });

                //_model.Images!.Clear();
                int count = 0;
                long size = 0;


                var albums = _model.MainModel.Albums.Where(d => d.IsTicked).Select(d => d.Id).ToList();
                var models = _model.MainModel.ImageModels.Where(d => d.IsTicked).Select(d => new ModelInfo { Name = d.Name, Hash = d.Hash, HashV2 = d.Hashv2 }).ToList();
                var tags = _model.MainModel.Tags.Where(d => d.IsTicked).Select(d => d.Id).ToList();

                if (queryOptions != null)
                {
                    QueryOptions = queryOptions;

                    ServiceLocator.MainModel.SelectedAlbumsCount = queryOptions.AlbumIds.Count;

                    foreach (var album in ServiceLocator.MainModel.Albums)
                    {
                        album.IsTicked = queryOptions.AlbumIds.Contains(album.Id);
                    }



                    _model.MainModel.HideNSFW = queryOptions.HideNSFW;
                    _model.MainModel.HideDeleted = queryOptions.HideDeleted;
                    _model.MainModel.HideUnavailable = queryOptions.HideUnavailable;

                    switch (queryOptions.SearchView)
                    {
                        case SearchView.Search:
                            _currentModeSettings.ViewMode = ViewMode.Search;
                            break;
                        case SearchView.Folder:
                            _currentModeSettings.ViewMode = ViewMode.Folder;
                            break;
                        case SearchView.Favorites:
                            _currentModeSettings.ViewMode = ViewMode.Search;
                            break;
                        case SearchView.Deleted:
                            _currentModeSettings.ViewMode = ViewMode.Search;
                            break;
                    }

                    _model.SearchSettings.SearchNodes = queryOptions.SearchNodes;
                    _model.SearchSettings.SearchAllProperties = queryOptions.SearchAllProperties;
                    _model.SearchSettings.SearchRawData = queryOptions.SearchRawData;

                    if (queryOptions.ComfyQueryOptions.SearchProperties != null)
                    {
                        _model.SearchSettings.IncludeNodeProperties = string.Join("\r\n", queryOptions.ComfyQueryOptions.SearchProperties);
                    }

                    _model.Filter = queryOptions.Filter.AsModel();

                    _model.SearchText = queryOptions.Query;
                }
                else
                {
                    if (ServiceLocator.MainModel.CurrentQuery != null)
                    {
                        ServiceLocator.MainModel.CurrentQuery.IsSelected = false;
                    }

                    QueryOptions = new QueryOptions()
                    {
                        AlbumIds = albums,
                        Models = models,
                        TagIds = tags,
                        TagsMode = _model.TagsMode,
                        Folder = _model.FolderPath == RootFolders ? null : _model.FolderPath,
                        FolderPaths = GetSelectedFolderFilter(),
                        SearchNodes = _model.SearchSettings.SearchNodes,
                        SearchAllProperties = _model.SearchSettings.SearchAllProperties,
                        SearchRawData = _model.SearchSettings.SearchRawData,
                        HideNSFW = _model.MainModel.HideNSFW,
                        HideDeleted = _model.MainModel.HideDeleted,
                        HideUnavailable = _model.MainModel.HideUnavailable,
                        ComfyQueryOptions = new ComfyQueryOptions()
                        {
                            SearchProperties = _model.SearchSettings.GetNodePropertiesList()
                        }
                    };

                    QueryOptions.Query = _model.SearchText;
                    QueryOptions.Filter = _model.Filter.AsFilter();

                }


                ServiceLocator.MainModel.HasQuery = QueryOptions.HasQuery;
                ServiceLocator.MainModel.HasFilter = QueryOptions.HasFilter;


                if (_currentModeSettings.Key == "folders")
                {
                    QueryOptions.SearchView = SearchView.Folder;
                }
                if (_currentModeSettings.Key == "favorites")
                {
                    QueryOptions.SearchView = SearchView.Favorites;
                }
                else if (_currentModeSettings.Key == "deleted")
                {
                    QueryOptions.SearchView = SearchView.Deleted;
                }

                Task.Run(() =>
                {

                    if (!string.IsNullOrEmpty(QueryOptions.Query))
                    {
                        if (_model.SearchHistory.Count == 0 || (_model.SearchHistory.Count > 0 && _model.SearchHistory[0] != QueryOptions.Query))
                        {

                            Dispatcher.Invoke(() =>
                            {
                                if (_model.SearchHistory.Count + 1 > 25)
                                {
                                    _model.SearchHistory.RemoveAt(_model.SearchHistory.Count - 1);
                                }

                                _model.SearchHistory.Insert(0, QueryOptions.Query);
                            });

                            _currentModeSettings.History = _model.SearchHistory.ToList();
                        }

                        _currentModeSettings.LastQuery = QueryOptions.Query;
                    }

                    (count, size) = ServiceLocator.DataStore.CountAndFileSizeEx(QueryOptions);

                    // Images added since shift the pages along, so go to where the image is now
                    // rather than where it was. The page given is the fallback if it has gone.
                    if (selectImageId > 0 && IsRandomView)
                    {
                        var position = ServiceLocator.DataStore.GetPosition(QueryOptions, GetSorting(), selectImageId);

                        if (position > 0)
                        {
                            startPage = (position - 1) / ServiceLocator.Settings.PageSize + 1;
                        }
                    }


                    Dispatcher.Invoke(() =>
                    {
                        _model.IsEmpty = count == 0;

                        if (_model.IsEmpty)
                        {
                            //_model.CurrentImage.;
                        }

                        _model.Pages = count / ServiceLocator.Settings.PageSize + (count % ServiceLocator.Settings.PageSize > 1 ? 1 : 0);


                        _model.Count = count;
                        _model.Size = size;

                        UpdateResults();


                        // SearchView.Folder is what makes LoadImageEntries list the folders, and it
                        // is driven by the mode key rather than ViewMode. Bailing out here when the
                        // two disagree left Manage Root Folders blank, because a root listing
                        // legitimately has no images of its own.
                        if (_currentModeSettings.ViewMode == ViewMode.Folder || QueryOptions.SearchView == SearchView.Folder)
                        {
                            if (_model.Pages == 0)
                            {
                                _model.Pages = 1;
                            }
                        }
                        else
                        {
                            if (_model.IsEmpty)
                            {
                                var noResults = GetLocalizedText("Search.NoResults");
                                _model.Page = 0;
                                _model.ResultStatus = noResults;
                                return;
                            }
                        }

                        // The setter clamps, so a stored page past the end of a shrunken result
                        // set lands on the last one rather than nowhere
                        _model.Page = startPage;

                        ThumbnailListView.Model.Pages = _model.Pages;
                        ThumbnailListView.Model.Page = _model.Page;

                        ThumbnailListView.SetPagingEnabled();
                    });

                    ReloadMatches(new ReloadOptions() { Focus = focus, IsEmpty = count == 0, SelectImageId = selectImageId });
                })
                .ContinueWith(d =>
                {
                    if (d.IsFaulted)
                    {
                        ServiceLocator.MessageService.Show(d.Exception.Message, "An error occured while searching", PopupButtons.OK);
                        _model.IsBusy = false;
                    }
                });

            }
            catch (Exception e)
            {
                ServiceLocator.MessageService.ShowMedium(e.Message, GetLocalizedText("Messages.Captions.Error"),
                    PopupButtons.OK);
            }
        }


        public QueryOptions QueryOptions
        {
            get => ServiceLocator.MainModel.QueryOptions;
            set => ServiceLocator.MainModel.QueryOptions = value;
        }

        public Sorting Sorting { get; private set; }

        /// <summary>
        /// The page's own view model, for the small number of callers outside it that need to read
        /// where the results currently are - the review, which records the page reached.
        /// </summary>
        public SearchModel Model => _model;

        /// <summary>
        /// Snapshots the view a review is being started against.
        /// </summary>
        /// <remarks>
        /// The query is cloned rather than referenced: the live one on MainModel is rebuilt and
        /// mutated by every subsequent search, which would rewrite the session underneath itself.
        /// A round trip through the serializer is the same thing that happens when the session is
        /// saved, so anything that would not survive it is better found here than on reload.
        /// </remarks>
        public ReviewSession CaptureReview()
        {
            var query = JsonSerializer.Deserialize<QueryOptions>(JsonSerializer.Serialize(QueryOptions))
                        ?? new QueryOptions();

            var session = new ReviewSession
            {
                ModeKey = _currentModeSettings.Key,
                SortBy = _model.SortBy,
                SortDirection = _model.SortDirection,
                PageSize = ServiceLocator.Settings.PageSize,
                Page = _model.Page < 1 ? 1 : _model.Page,
                LastImageId = _model.SelectedImageEntry?.Id ?? 0,
                SuspendedHideNSFW = _model.MainModel.HideNSFW,
                SuspendedHideDeleted = _model.MainModel.HideDeleted,
                StartedUtc = DateTime.UtcNow
            };

            // Marking an image while it is being hidden by one of these would drop it out of the
            // results and shift every page behind it, so the review runs with them off and puts
            // them back on the way out
            query.HideNSFW = false;
            query.HideDeleted = false;

            session.QueryOptions = query;

            return session;
        }

        /// <summary>
        /// Records where the review has got to, so the position survives even without a clean
        /// shutdown. Cheap enough to call on every page turn - the settings write behind it is
        /// debounced, and it does nothing at all when no review is running.
        /// </summary>
        public void SaveReviewProgress()
        {
            if (!_model.MainModel.IsReviewing) return;

            ServiceLocator.ExtendedSettings.UpdateReviewProgress(_model.Page, _model.SelectedImageEntry?.Id ?? 0);
        }

        /// <summary>
        /// Puts the view back to a saved query, sort, page and selected image - a review's, or the
        /// view that was showing before one started.
        /// </summary>
        public void ApplyReview(ReviewSession session, bool focus = false)
        {
            if (session.QueryOptions == null) return;

            SetView(session.ModeKey);

            // Assigning either of these fires a reload of its own, so leave them alone unless they
            // actually differ - the search below is the one that matters
            if (!string.IsNullOrEmpty(session.SortBy) && _model.SortBy != session.SortBy)
            {
                _model.SortBy = session.SortBy;
            }

            if (!string.IsNullOrEmpty(session.SortDirection) && _model.SortDirection != session.SortDirection)
            {
                _model.SortDirection = session.SortDirection;
            }

            SearchImages(session.QueryOptions, focus, session.Page, session.LastImageId);
        }

        /// <summary>
        /// The view as it stands, to come back to after a review has taken it over.
        /// </summary>
        /// <remarks>
        /// The same snapshot a review is started from, except that it keeps the user's own hide
        /// settings in the query: the review switches them off, and this has to put them back.
        /// </remarks>
        public ReviewSession CaptureView()
        {
            var view = CaptureReview();

            view.QueryOptions!.HideNSFW = view.SuspendedHideNSFW;
            view.QueryOptions.HideDeleted = view.SuspendedHideDeleted;

            return view;
        }

        private void ModelOnPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SearchModel.SelectedImageEntry))
            {
                if (_keepPreview)
                {
                    // A background reload putting the selection back - the preview already shows
                    // this image, and reloading it would restart a playing video
                }
                else if (_model.SelectedImageEntry != null)
                {
                    LoadPreviewImage(_model.SelectedImageEntry.Path, _model.SelectedImageEntry);
                }
                else
                {
                    _model.CurrentImage = new ImageViewModel();
                }
            }
            else if (e.PropertyName == nameof(SearchModel.SortBy))
            {
                ServiceLocator.Settings.SortBy = _model.SortBy;

                ReloadMatches(new ReloadOptions() { Focus = true });
            }
            else if (e.PropertyName == nameof(SearchModel.SortDirection))
            {
                ServiceLocator.Settings.SortDirection = _model.SortDirection;

                ReloadMatches(new ReloadOptions() { Focus = true });
            }
            else if (e.PropertyName == nameof(SearchModel.TagsMode))
            {
                ServiceLocator.Settings.TagsMode = _model.TagsMode;

                QueryOptions.TagsMode = _model.TagsMode;

                ReloadMatches(new ReloadOptions() { Focus = true });
            }
            //else if (e.PropertyName == nameof(SearchModel.Page))
            //{
            //    ReloadMatches(true);
            //}
            else if (e.PropertyName == nameof(SearchModel.SearchText))
            {
                if (string.IsNullOrEmpty(_model.SearchText))
                {
                    GetRandomHint();
                }

            }
        }

        private CancellationTokenSource? _loadPreviewBitmapCts;

        public void LoadPreviewImage(string path, ImageEntry? image = null, bool updateViewed = true)
        {
            try
            {
                if (image is { EntryType: EntryType.Folder })
                {
                    var emptyModel = new ImageViewModel();
                    emptyModel.ToggleParameters = new RelayCommand<object>((o) => ToggleInfo());
                    emptyModel.ToggleSideParameters = new RelayCommand<object>((o) => ToggleSideInfo());
                    emptyModel.Path = path;
                    //emptyModel.IsMessageVisible = true;
                    //emptyModel.Message = GetLocalizedText("Search.LoadPreview.MediaUnavailable");

                    _model.CurrentImage = emptyModel;

                    PreviewPane.ResetZoom();
                    return;
                }

                if (_loadPreviewBitmapCts != null)
                {
                    _loadPreviewBitmapCts.Cancel();
                }

                _loadPreviewBitmapCts = new CancellationTokenSource();


                if (!File.Exists(path))
                {
                    var emptyModel = new ImageViewModel();
                    emptyModel.ToggleParameters = new RelayCommand<object>((o) => ToggleInfo());
                    emptyModel.ToggleSideParameters = new RelayCommand<object>((o) => ToggleSideInfo());
                    emptyModel.Path = path;
                    emptyModel.IsMessageVisible = true;
                    emptyModel.Message = GetLocalizedText("Search.LoadPreview.MediaUnavailable");

                    _model.CurrentImage = emptyModel;

                    PreviewPane.ResetZoom();

                    return;
                }

                var parameters = Metadata.ReadFromFile(path, new ComfyUIParser(ServiceLocator.NodePropertyCache));

                var old = _model.CurrentImage.IsParametersVisible;
                var oldSide = _model.CurrentImage.IsSideParametersVisible;

                var imageViewModel = new ImageViewModel();
                imageViewModel.IsParametersVisible = old;
                imageViewModel.IsSideParametersVisible = oldSide;
                imageViewModel.ToggleParameters = new RelayCommand<object>((o) => ToggleInfo());
                imageViewModel.ToggleSideParameters = new RelayCommand<object>((o) => ToggleSideInfo());
                imageViewModel.OpenAlbumCommand = new RelayCommand<Album>((o) =>
                {
                    var albumModel = ServiceLocator.MainModel.Albums.First(d => d.Id == o.Id);
                    OpenAlbum(albumModel);
                });
                imageViewModel.RemoveFromAlbumCommand = new RelayCommand<Album>(RemoveFromAlbum);

                if (image != null)
                {
                    imageViewModel.Id = image.Id;
                    imageViewModel.Favorite = image.Favorite;
                    imageViewModel.Date = image.CreatedDate.ToString("G", LocalizeDictionary.CurrentCulture);
                    imageViewModel.Rating = image.Rating;
                    imageViewModel.NSFW = image.NSFW;
                    imageViewModel.ForDeletion = image.ForDeletion;
                    imageViewModel.IsInQuickAlbum = ServiceLocator.AlbumService.IsInQuickAlbum(image.Id);
                    imageViewModel.Albums = ServiceLocator.DataStore.GetImageAlbums(image.Id);
                    var albumLookup = imageViewModel.Albums.ToDictionary(x => x.Id);

                    //foreach (var album in _model.MainModel.Albums)
                    //{
                    //    album.IsTicked = albumLookup.ContainsKey(album.Id);
                    //}

                }

                Task.Run(() =>
                {
                    imageViewModel.IsLoading = true;
                    try
                    {
                        var sourceImage = GetBitmapImage(path);
                        Dispatcher.Invoke(() =>
                        {
                            _model.CurrentImage.Image = sourceImage;
                        });

                    }
                    finally
                    {
                        Dispatcher.Invoke(() =>
                        {
                            imageViewModel.IsLoading = false;
                        });
                    }

                }, _loadPreviewBitmapCts.Token);

                if (parameters != null)
                {
                    imageViewModel.HasError = parameters.HasError;
                    imageViewModel.ErrorMessage = parameters.ErrorMessage;

                    imageViewModel.Path = parameters.Path;
                    imageViewModel.Prompt = parameters.Prompt?.Trim();
                    imageViewModel.NegativePrompt = parameters.NegativePrompt?.Trim();
                    imageViewModel.OtherParameters = parameters.OtherParameters?.Trim();
                    imageViewModel.CFGScale = parameters.CFGScale;
                    imageViewModel.Steps = parameters.Steps;
                    imageViewModel.Sampler = parameters.Sampler;

                    imageViewModel.Width = parameters.Width;
                    imageViewModel.Height = parameters.Height;

                    imageViewModel.ModelHash = parameters.ModelHash;
                    imageViewModel.Seed = parameters.Seed;
                    imageViewModel.AestheticScore = $"{parameters.AestheticScore}";

                    imageViewModel.Workflow = parameters.Workflow;
                    imageViewModel.Type = parameters.Type;

                    try
                    {
                        var parser = new ComfyUIParser(ServiceLocator.NodePropertyCache);
                        imageViewModel.Nodes = parser.Parse(parameters.WorkflowId, parameters.Workflow);
                    }
                    catch
                    {
                    }

                    imageViewModel.ImageTags = ServiceLocator.TagService.GetImageTagViews(imageViewModel.Id);

                    var notFound = GetLocalizedText("Metadata.Modelname.NotFound");

                    if (_modelLookup != null)
                    {
                        var models = _modelLookup.Where(m =>
                            !string.IsNullOrEmpty(parameters.ModelHash) &&
                            (String.Equals(m.Hash, parameters.ModelHash, StringComparison.CurrentCultureIgnoreCase)
                             ||
                             (m.SHA256 != null && string.Equals(m.SHA256.Substring(0, parameters.ModelHash.Length), parameters.ModelHash, StringComparison.CurrentCultureIgnoreCase))
                             ||
                             parameters.Model == m.Filename
                            ));

                        if (models.Any())
                        {
                            imageViewModel.ModelName = string.Join(", ", models.Select(m => m.Filename).Distinct());
                        }
                        else
                        {
                            imageViewModel.ModelName = notFound;
                        }
                    }
                    else
                    {
                        imageViewModel.ModelName = notFound;
                    }

                }

                _model.CurrentImage = imageViewModel;

                LoadVideoInfo(imageViewModel, path);

                if (updateViewed)
                {
                    ServiceLocator.FileService.UpdateViewed(imageViewModel.Id);
                }

                //PreviewPane.ResetZoom();

                OnCurrentImageChange?.Invoke(_model.CurrentImage);
            }
            catch (FileNotFoundException)
            {
                var notFound = GetLocalizedText("Search.LoadPreview.ImageNotFound");
                var caption = GetLocalizedText("Search.LoadPreview.ImageNotFound.Caption");

                ServiceLocator.MessageService.ShowMedium(notFound, caption, PopupButtons.OK);
            }
            catch (Exception ex)
            {
                ServiceLocator.MessageService.ShowMedium($"{ex.Message}", "An error occured", PopupButtons.OK);
            }
        }


        public static BitmapImage? GetBitmapImage(string path)
        {
            BitmapImage? bitmap = null;

            using var stream = Path.GetExtension(path) == ".mp4"
                ? FrameExtractor.ExtractFrameToPNG(path)
                : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

            bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();

            return bitmap;
        }


        public void SetOpacityView(bool value)
        {
            _model.ImageOpacity = value ? 0.35f : 1.0f;
        }

        public void SetIconVisibility(bool value)
        {
            _model.HideIcons = value;
        }

        /// <summary>
        /// Set while a background reload moves the selection without the user having asked, so
        /// the preview is left alone. See <see cref="SetSelectedImageEntry"/>.
        /// </summary>
        private bool _keepPreview;

        /// <summary>
        /// Changes the selection, optionally without reloading the preview. Auto refresh reloads
        /// the results every time a new file is picked up, and a reloaded preview restarts the
        /// video in it from the beginning.
        /// </summary>
        private void SetSelectedImageEntry(ImageEntry? entry, bool keepPreview)
        {
            _keepPreview = keepPreview;

            try
            {
                _model.SelectedImageEntry = entry;
            }
            finally
            {
                _keepPreview = false;
            }
        }

        /// <summary>
        /// True if the preview is showing this image and the file is still there to show.
        /// </summary>
        private bool IsInPreview(int imageId)
        {
            return imageId > 0
                   && _model.CurrentImage is { } current
                   && current.Id == imageId
                   && !string.IsNullOrEmpty(current.Path)
                   && File.Exists(current.Path);
        }

        /// <summary>
        /// Puts the selection back on the image the user was looking at before a reload that
        /// carried no cursor of its own - auto refresh reacting to a newly scanned image, mostly.
        /// Returns false if that image is no longer in the results, leaving the caller to decide.
        /// </summary>
        /// <remarks>
        /// Matched by id rather than by object or index: <see cref="LoadImageEntries"/> reuses the
        /// existing entries and overwrites them in place, so the same object at the same index can
        /// describe a different image once a new one arrives.
        /// </remarks>
        private bool TryRestoreSelection(int imageId, bool focus)
        {
            if (imageId <= 0 || _model.Images is not { Count: > 0 }) return false;

            var index = -1;

            for (var i = 0; i < _model.Images.Count; i++)
            {
                var entry = _model.Images[i];

                if (!entry.IsEmpty && entry.Id == imageId)
                {
                    index = i;
                    break;
                }
            }

            if (index < 0) return false;

            var restored = _model.Images[index];

            // Usually a different entry object from before, since a new image shifts everything
            // along, so the selection changes even though the image has not
            SetSelectedImageEntry(restored, IsInPreview(imageId) && _model.CurrentImage.Path == restored.Path);

            // Same reason as the cursor placement above - the reloaded containers do not exist
            // until the layout pass has run
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
                new Action(() => ThumbnailListView.SelectItem(index, focus)));

            return true;
        }

        /// <summary>
        /// Loads current search results without updating the count
        /// </summary>
        /// <param name="options"></param>
        public void ReloadMatches(ReloadOptions? options)
        {
            var restoreImageId = 0;
            var gridHadFocus = false;

            // Whoever asked for the reload may be holding something until it hears back - arrow
            // key navigation switches itself off while a page turns - so it has to hear back once,
            // and only once, whether or not the reload worked
            var completed = false;

            void Complete()
            {
                if (completed) return;

                completed = true;

                options?.OnCompleted?.Invoke();
            }

            Task.Run(() =>
            {
                Dispatcher.Invoke(() =>
                {
                    _model.IsBusy = true;

                    // Remember what the user was on before the reload takes it away. The entries
                    // are recycled in place and a new image shifts everything along, so the id is
                    // the only thing that still means the same afterwards.
                    restoreImageId = options is { SelectImageId: > 0 }
                        ? options.SelectImageId
                        : _model.SelectedImageEntry?.Id ?? 0;
                    gridHadFocus = ThumbnailListView.IsKeyboardFocusWithin;
                });

                try
                {
                    LoadImageEntries();
                    ThumbnailListView.ResetView(options);
                    Dispatcher.Invoke(() =>
                    {
                        Complete();

                        _loadedMode = _currentModeSettings.Key;

                        if (options is { SelectImageId: > 0 } && TryRestoreSelection(options.SelectImageId, true))
                        {
                            // Back on the image that was asked for
                        }
                        else if (options is not null && _model.Images is { Count: > 0 })
                        {
                            var empty = _model.Images.FirstOrDefault(d => d.IsEmpty);

                            var lastIndex = _model.Images.Count - 1;

                            if (empty != null)
                            {
                                lastIndex = _model.Images.IndexOf(empty) - 1;
                            }

                            ThumbnailListView.SelectedIndex = options.CursorPosition switch
                            {
                                CursorPosition.Start => 0,
                                CursorPosition.End => lastIndex,
                                _ => 0
                            };

                            _model.SelectedImageEntry = options.CursorPosition switch
                            {
                                CursorPosition.Start => _model.Images[0],
                                CursorPosition.End => _model.Images[lastIndex],
                                _ => _model.Images[0]
                            };

                            if (options.CursorPosition == CursorPosition.Start)
                            {
                                ThumbnailListView.ScrollToTop();
                            }
                            else if (options.CursorPosition == CursorPosition.End)
                            {
                                ThumbnailListView.ScrollToBottom();
                            }

                            // The item containers for the page just loaded do not exist until the
                            // layout pass runs, so focusing now would land on a container from the
                            // previous page and lose focus the moment it is replaced - which is how
                            // arrow key navigation stopped working after crossing a page boundary.
                            // Scrolling first for the same reason: it moves focus if it comes after.
                            Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
                                new Action(() => ThumbnailListView.FocusCurrentItem()));

                            //ServiceLocator.MainModel.SelectedImages.Clear();
                            //ServiceLocator.MainModel.SelectedImages.Add(_model.SelectedImageEntry);
                        }
                        else if (!TryRestoreSelection(restoreImageId, gridHadFocus))
                        {
                            // Pushed off the page by new arrivals, most likely. The selection has
                            // nothing to point at, but the preview is left showing - and playing -
                            // what the user was watching rather than going blank under them.
                            var keepPreview = IsInPreview(restoreImageId);

                            SetSelectedImageEntry(null, keepPreview);

                            // The reload has already cleared the selection, so nothing changes
                            // above that would blank the preview
                            if (!keepPreview)
                            {
                                _model.CurrentImage = new ImageViewModel();
                            }
                        }

                    });
                }
                catch (Exception ex)
                {
                    // This runs on a task nobody awaits, so without this a failure disappears
                    // without trace and all that is left is a page that did not load
                    Logger.Log($"Reloading results failed{Environment.NewLine}{ex}");
                }
                finally
                {
                    _model.IsBusy = false;

                    // On failure the callback above never ran. Previously that left paging latched
                    // on, and arrow key navigation - in the grid and the full screen viewer alike -
                    // stayed dead until the application was restarted
                    if (!completed)
                    {
                        Dispatcher.Invoke(() => Complete());
                    }
                }

            });
        }

        private List<ImageEntry> GetFolders(long rId)
        {

            var foldersEntries = new List<ImageEntry>();

            // TODO: Better way to determine if root folders view

            if (QueryOptions.Folder == null)
            {
                var folders = ServiceLocator.FolderService.RootFolders;

                foreach (var folder in folders)
                {
                    var imageEntry = new ImageEntry(rId)
                    {
                        Id = folder.Id,
                        Path = folder.Path,
                        FileName = Path.GetFileName(folder.Path),
                        Name = ServiceLocator.FolderService.GetRootFolderName(folder.Path),
                        EntryType = EntryType.RootFolder,
                        IsRecursive = folder.Recursive,
                        IsWatched = folder.Watched,
                        Unavailable = folder.Unavailable,
                        IsEmpty = false,
                    };

                    foldersEntries.Add(imageEntry);
                }
            }
            else
            {
                var folders = Directory.GetDirectories(QueryOptions.Folder);

                foreach (var folder in folders.OrderBy(d => d))
                {
                    var imageEntry = new ImageEntry(rId)
                    {
                        Id = 0,
                        Path = folder,
                        FileName = Path.GetFileName(folder),
                        Name = Path.GetFileName(folder),
                        EntryType = EntryType.Folder
                    };

                    foldersEntries.Add(imageEntry);
                }
            }

            return foldersEntries;
        }

        private Sorting GetSorting() => IsRandomView
            ? Sorting.Shuffled(_shuffleSeed)
            : new Sorting(_model.SortBy, _model.SortDirection);

        private List<ImageEntry> GetSearchResults(long rId)
        {

            var paging = new Paging()
            {
                PageSize = ServiceLocator.Settings.PageSize,
                Offset = ServiceLocator.Settings.PageSize * (_model.Page - 1)
            };

            Sorting = GetSorting();

            IEnumerable<ImageView> matches = Enumerable.Empty<ImageView>();

            matches = Time(() => ServiceLocator.DataStore
                .SearchEx(QueryOptions,
                    Sorting,
                    paging
                ));


            var count = 0;
            var images = new List<ImageEntry>();

            // One read per page rather than a query per thumbnail
            ServiceLocator.AlbumService.RefreshQuickAlbum();

            foreach (var file in matches)
            {
                var imageEntry = new ImageEntry(rId)
                {
                    Id = file.Id,
                    Favorite = file.Favorite,
                    ForDeletion = file.ForDeletion,
                    Rating = file.Rating,
                    Score = $"{file.AestheticScore:0.0}",
                    Path = file.Path,
                    CreatedDate = file.CreatedDate,
                    FileName = Path.GetFileName(file.Path),
                    Name = Path.GetFileName(file.Path),
                    NSFW = file.NSFW,
                    EntryType = EntryType.File,
                    AlbumCount = file.AlbumCount,
                    Dispatcher = Dispatcher,
                    HasError = file.HasError,
                    Type = file.Type,
                    IsInQuickAlbum = ServiceLocator.AlbumService.IsInQuickAlbum(file.Id),
                };

                images.Add(imageEntry);

                count++;
            }

            return images;

        }

        private void LoadImageEntries()
        {
            ServiceLocator.ThumbnailService.StopCurrentBatch();

            var rId = ServiceLocator.ThumbnailService.StartBatch();

            List<ImageEntry> folderEntries = new List<ImageEntry>();
            List<ImageEntry> separatorEntries = new List<ImageEntry>() { new ImageEntry(0) { EntryType = EntryType.Separator } };
            List<ImageEntry> imageEntries = new List<ImageEntry>();


            if (QueryOptions.SearchView == SearchView.Folder && _model.Page == 1)
            {
                if (QueryOptions.Folder != null && !Directory.Exists(QueryOptions.Folder))
                {
                    _ = ServiceLocator.MessageService.ShowMedium(GetLocalizedText("Search.Folders.Unavailable"),
                        GetLocalizedText("Search.Folders.Unavailable.Title"), PopupButtons.OK);
                    ServiceLocator.MainModel.CurrentFolder.IsUnavailable = true;
                    return;
                }

                folderEntries = GetFolders(rId);
            }

            imageEntries = GetSearchResults(rId);

            var totalEntries = folderEntries.Count + 1 + imageEntries.Count;

            var sw = new Stopwatch();
            sw.Start();

            // Instead of creating a new set of ImageEntries every time the search results are updated,
            // create a base set (Max # of results per page) and update the values  with the new results.
            // This prevents WPF from destroying and recreating the controls which is slow.

            // However, we still need to prevent WPF from showing the now empty thumbnails and prevent the user
            // from navigating to them, so we need to implement additional logic around to account for the empty
            // thumbnails. The IsEmpty property is used to mark a thumbnail as unused and hidden.

            Dispatcher.Invoke(() =>
            {
                if (_model.Images == null)
                {
                    _model.Images = new ObservableCollection<ImageEntry>(folderEntries.Concat(separatorEntries).Concat(imageEntries));
                }
                else if (_model.Images.Count != totalEntries)
                {
                    // In case there are more entries than currently available, extend the collection
                    if (totalEntries > _model.Images.Count)
                    {
                        var difference = totalEntries - _model.Images.Count;

                        for (var i = 0; i < difference; i++)
                        {
                            _model.Images.Add(new ImageEntry(0));
                        }
                    }
                    else if (totalEntries < _model.Images.Count)
                    {
                        // presumably some logic here to return the size back to # of results per page,
                        // But keeping the items at max doesn't seem to affect performance
                    }
                }

                // Overwrite existing ImageEntries with the latest search results

                // Render the folders first, if there are any
                for (var i = 0; i < folderEntries.Count; i++)
                {
                    var dest = _model.Images[i];
                    var src = folderEntries[i];

                    dest.PropertyChanged -= ImageEntry_OnPropertyChanged;
                    dest.BatchId = src.BatchId;
                    dest.Id = src.Id;
                    dest.EntryType = src.EntryType;
                    dest.Name = src.Name;
                    dest.Favorite = src.Favorite;
                    dest.ForDeletion = src.ForDeletion;
                    dest.Rating = src.Rating;
                    dest.Score = src.Score;
                    dest.NSFW = src.NSFW;
                    dest.FileName = src.FileName;
                    dest.Path = src.Path;
                    dest.CreatedDate = src.CreatedDate;
                    dest.AlbumCount = src.AlbumCount;
                    dest.IsInQuickAlbum = src.IsInQuickAlbum;
                    dest.Albums = src.Albums;
                    dest.HasError = src.HasError;
                    dest.Unavailable = src.Unavailable;
                    dest.LoadState = LoadState.Unloaded;
                    dest.Dispatcher = Dispatcher;
                    dest.Thumbnail = null;
                    dest.IsEmpty = false;
                    dest.Type = src.Type;
                    //dest.Count = src.Count;
                    //dest.Size = src.Size;

                    if (dest.EntryType == EntryType.RootFolder)
                    {
                        dest.IsRecursive = src.IsRecursive;
                        dest.IsWatched = src.IsWatched;
                        dest.PropertyChanged += ImageEntry_OnPropertyChanged;

                        Task.Run(() =>
                        {
                            var (count, size) = ServiceLocator.DataStore.FolderCountAndSize(dest.Id);
                            Dispatcher.Invoke(() =>
                            {
                                dest.Count = count;
                                dest.Size = size;
                            });
                        });
                    }
                    else
                    {
                        dest.IsRecursive = false;
                        dest.IsWatched = false;
                    }

                }


                var offset = folderEntries.Count;

                // Add a Separator if folder view

                if (folderEntries.Count > 0 && imageEntries.Count > 0)
                {
                    var dest = _model.Images[offset];

                    dest.BatchId = 0;
                    dest.Id = 0;
                    dest.EntryType = EntryType.Separator;
                    dest.Name = "";
                    dest.Favorite = false;
                    dest.ForDeletion = false;
                    dest.Rating = null;
                    dest.Score = "";
                    dest.NSFW = false;
                    dest.FileName = "";
                    dest.Path = "";
                    dest.CreatedDate = DateTime.MinValue;
                    dest.AlbumCount = 0;
                    dest.IsInQuickAlbum = false;
                    dest.Albums = Enumerable.Empty<string>();
                    dest.HasError = false;
                    dest.Unavailable = false;
                    dest.LoadState = LoadState.Loaded;
                    dest.Dispatcher = Dispatcher;
                    dest.Thumbnail = null;
                    dest.IsEmpty = false;
                    dest.IsRecursive = false;
                    dest.IsWatched = false;
                    dest.Count = 0;
                    dest.Size = 0;
                    dest.Type = ImageType.Image;
                    dest.PropertyChanged -= ImageEntry_OnPropertyChanged;

                    offset += 1;
                }

                // Render images
                for (var i = 0; i < imageEntries.Count; i++)
                {
                    var dest = _model.Images[offset + i];
                    var src = imageEntries[i];

                    // TODO: What happens when we switch from a folder to an image?
                    // 

                    dest.PropertyChanged -= ImageEntry_OnPropertyChanged;

                    dest.BatchId = src.BatchId;
                    dest.Id = src.Id;
                    dest.EntryType = src.EntryType;
                    dest.Name = src.Name;
                    dest.Favorite = src.Favorite;
                    dest.ForDeletion = src.ForDeletion;
                    dest.Rating = src.Rating;
                    dest.Score = src.Score;
                    dest.NSFW = src.NSFW;
                    dest.FileName = src.FileName;
                    dest.Path = src.Path;
                    dest.CreatedDate = src.CreatedDate;
                    dest.AlbumCount = src.AlbumCount;
                    dest.IsInQuickAlbum = src.IsInQuickAlbum;
                    dest.Albums = src.Albums;
                    dest.HasError = src.HasError;
                    dest.Unavailable = !File.Exists(src.Path);
                    dest.LoadState = LoadState.Unloaded;
                    dest.Dispatcher = Dispatcher;
                    dest.Thumbnail = null;
                    dest.IsEmpty = false;
                    dest.Type = src.Type;


                    dest.IsRecursive = false;
                    dest.IsWatched = false;
                    dest.Count = 0;
                    dest.Size = src.Size;
                }

                offset += imageEntries.Count;

                // Clear our any remaining entries (IsEmpty = true)

                for (var i = offset; i < _model.Images.Count; i++)
                {
                    _model.Images[i].PropertyChanged -= ImageEntry_OnPropertyChanged;
                    _model.Images[i].Clear();
                }

                ThumbnailListView.ReloadThumbnailsView();

                // The preview stays as it is: clearing the grid's selection clears the model's
                // through the bindings, and blanking the preview here would restart a playing video
                // even when the same image is about to be selected again. ReloadMatches settles both
                // once the page is in.
                _keepPreview = true;

                try
                {
                    ThumbnailListView.ClearSelection();
                    _model.SelectedImageEntry = null;
                }
                finally
                {
                    _keepPreview = false;
                }
            });

            sw.Stop();

            Debug.WriteLine($"Loaded in {sw.ElapsedMilliseconds:#,###,##0}ms");
        }

        private void ImageEntry_OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            var imageEntry = ((ImageEntry)sender);

            switch (e.PropertyName)
            {
                case nameof(ImageEntry.IsRecursive):
                case nameof(ImageEntry.IsWatched):
                    ServiceLocator.FolderService.UpdateRootFolder(imageEntry.Id, imageEntry.Path, imageEntry.IsWatched, imageEntry.IsRecursive, e.PropertyName);
                    break;
            }
        }

        public void RefreshThumbnails()
        {
            if (_model.Images != null)
            {
                foreach (var image in _model.Images)
                {
                    ServiceLocator.ThumbnailService.QueueImage(image);
                }
            }
        }

        private ModeSettings GetModeSettings(string mode)
        {
            if (!_modeSettings.TryGetValue(mode, out var settings))
            {
                settings = new ModeSettings();
            }
            return settings;
        }

        public void SetView(string mode, string? context = null)
        {
            // Every way out of the Random view comes through here, as does coming back to it from
            // Settings and the like, while its results are still loaded
            if (_currentModeSettings != null && IsRandomView && _loadedMode == "random" && _model.Page > 0)
            {
                _randomPosition = (_model.Page, _model.SelectedImageEntry?.Id ?? _model.CurrentImage?.Id ?? 0);
            }

            _currentModeSettings = GetModeSettings(mode);
            _model.IsFilterVisible = false;


            if (mode != "folders")
            {
                ServiceLocator.FolderService.ClearSelection();
            }
            else
            {
                if (ServiceLocator.MainModel.CurrentFolder != null)
                {
                    ServiceLocator.MainModel.CurrentFolder.IsSelected = true;
                }
                else
                {
                    ServiceLocator.MainModel.CurrentFolder = FolderViewModel.Home;
                }
            }

            _model.CurrentMode = mode;
            _model.CurrentViewMode = _currentModeSettings.ViewMode;
            //_model.SearchText = _currentModeSettings.LastQuery;

            ServiceLocator.SearchService.CurrentViewMode = _currentModeSettings.ViewMode;

            _model.SearchHistory = new ObservableCollection<string?>(_currentModeSettings.History);

            if (context != null)
            {
                _model.ModeName = $"{_currentModeSettings.Name} - {context}";
            }
            else
            {
                _model.ModeName = _currentModeSettings.Name;
            }
        }


        private void SearchTermTextBox_OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            switch (e.Key)
            {
                case Key.Down:
                    SearchTermTextBox.IsDropDownOpen = true;
                    e.Handled = true;
                    break;
            }
        }

        public void SetModels(ICollection<Model> modelsCollection)
        {
            _modelLookup = modelsCollection;
        }

        private readonly ConcurrentDictionary<string, VideoInfo> _videoInfoCache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Reads a video's technical details off the UI thread and hands them to the view model.
        /// Deliberately not stored in the database - the schema has to stay exactly what the
        /// original Diffusion Toolkit expects.
        /// </summary>
        private void LoadVideoInfo(ImageViewModel imageViewModel, string path)
        {
            if (imageViewModel.Type != ImageType.Video) return;

            if (_videoInfoCache.TryGetValue(path, out var cached))
            {
                imageViewModel.VideoInfo = new VideoInfoViewModel(cached);
                return;
            }

            Task.Run(() =>
            {
                VideoInfo info;

                try
                {
                    info = VideoInfoReader.Read(path);
                }
                catch (Exception e)
                {
                    Logger.Log($"Failed to read video info for {path}: {e.Message}");
                    return;
                }

                _videoInfoCache[path] = info;

                Dispatcher.Invoke(() =>
                {
                    // The user may have moved on while we were reading
                    if (!ReferenceEquals(_model.CurrentImage, imageViewModel)) return;

                    imageViewModel.VideoInfo = new VideoInfoViewModel(info);
                });
            });
        }

        /// <summary>
        /// Reorders the sidebar album list by drag and drop, persisting the new order.
        /// </summary>
        /// <remarks>
        /// Writes the existing Album.Order column and switches the sort to Custom, which is the
        /// app's own ordering feature - no schema change and the original app honours it too.
        /// The quick album is pinned to the top and stays out of the reordering.
        /// </remarks>
        private void Albums_OnDragSortDrop(object sender, RoutedEventArgs e)
        {
            if (e is not DragSortDropEventArgs dropArgs) return;

            var albums = _model.MainModel.Albums;

            if (albums == null) return;

            var sourceIndex = dropArgs.SourceIndex;
            var targetIndex = dropArgs.TargetIndex;

            if (sourceIndex == targetIndex) return;
            if (sourceIndex < 0 || sourceIndex >= albums.Count) return;
            if (targetIndex < 0 || targetIndex >= albums.Count) return;

            // Dragging the pinned quick album, or dropping above it, would fight the pinning
            if (albums[sourceIndex].IsQuickAlbum) return;
            if (albums[targetIndex].IsQuickAlbum) return;

            var item = albums[sourceIndex];
            albums.RemoveAt(sourceIndex);
            albums.Insert(targetIndex, item);

            for (var i = 0; i < albums.Count; i++)
            {
                albums[i].Order = i + 1;
            }

            ServiceLocator.Settings.SortAlbumsBy = "Custom";

            var ordered = albums.Select(a => new Album() { Id = a.Id, Name = a.Name, Order = a.Order }).ToList();

            Task.Run(() =>
            {
                try
                {
                    ServiceLocator.DataStore.UpdateAlbumsOrder(ordered);
                }
                catch (Exception exception)
                {
                    Logger.Log($"Failed to save album order: {exception.Message}");
                }
            });
        }

        /// <summary>
        /// Rebuilds the current video's view model so the pane picks up changed field toggles.
        /// </summary>
        private void RefreshVideoInfo()
        {
            Dispatcher.Invoke(() =>
            {
                var current = _model.CurrentImage;

                if (current is not { Type: ImageType.Video }) return;
                if (current.Path == null || !_videoInfoCache.TryGetValue(current.Path, out var info)) return;

                current.VideoInfo = new VideoInfoViewModel(info);
            });
        }

        /// <summary>
        /// Toggles the full screen viewer's info overlay. The docked pane has its own toggle -
        /// see <see cref="ToggleSideInfo"/> - so the two don't move together.
        /// </summary>
        public void ToggleInfo()
        {
            _model.CurrentImage.IsParametersVisible = !_model.CurrentImage.IsParametersVisible;
        }

        /// <summary>
        /// Toggles the docked preview pane's info overlay.
        /// </summary>
        public void ToggleSideInfo()
        {
            _model.CurrentImage.IsSideParametersVisible = !_model.CurrentImage.IsSideParametersVisible;
        }

        public void SetThumbnailSize(int thumbnailSize)
        {
            ThumbnailListView.SetThumbnailSize(thumbnailSize);
            RefreshThumbnails();
        }

        private void SetAccordionResizeableState()
        {
            var stackPanel = GetChildOfType<StackPanel>(NavigationScrollViewer);
            if (stackPanel != null)
            {
                var children = GetChildrenOfType<AccordionControl>(stackPanel);
                var items = children.Where(c => c.Visibility == Visibility.Visible).ToList();
                for (var i = 0; i < items.Count; i++)
                {
                    items[i].CanResize = i < items.Count - 1;
                }
            }
        }

        private static T? GetChildOfType<T>(DependencyObject depObj) where T : DependencyObject
        {
            if (depObj == null) return null;

            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(depObj); i++)
            {
                var child = VisualTreeHelper.GetChild(depObj, i);

                var result = (child as T) ?? GetChildOfType<T>(child);
                if (result != null) return result;
            }
            return null;
        }

        private static IEnumerable<T> GetChildrenOfType<T>(DependencyObject depObj) where T : DependencyObject
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(depObj); i++)
            {
                var child = VisualTreeHelper.GetChild(depObj, i);
                if (child is T result) yield return result;
            }
        }

        private Action? _debounceCollapseNavigation;
        private bool _navigationAutoCollapsed;

        /// <summary>
        /// True while the pointer is over the main window's view bar, which is adjacent to the pane
        /// and therefore not somewhere the pane should hide.
        /// </summary>
        private bool _pointerOverViewBar;


        /// <summary>
        /// Set while the auto-hide layout drives the navigation columns itself. The widths it
        /// writes describe the overlay, not a size the user chose, so they must not be persisted -
        /// collapsing column 0 to zero would otherwise be saved and restored as a zero-width pane.
        /// </summary>
        private bool _suppressNavWidthPersist;

        /// <summary>
        /// Width of the strip at the left edge that brings an auto-hidden navigation pane back.
        /// </summary>
        private const int NavigationRevealZone = 12;

        private static bool AutoHideEnabled => ServiceLocator.ExtendedSettings.AutoCollapseNavigationPane;

        /// <summary>
        /// Turns auto-hide on or off from the button at the foot of the pane. Switching it off
        /// always leaves the pane showing, so it can never be left hidden with no way back.
        /// </summary>
        public void SetNavigationAutoHide(bool enabled)
        {
            ServiceLocator.ExtendedSettings.AutoCollapseNavigationPane = enabled;
            _model.MainModel.IsNavigationAutoHideEnabled = enabled;

            if (!enabled)
            {
                _navigationAutoCollapsed = false;
                SetNavigationVisible(_model.MainModel.Settings is { NavigationSection.ShowSection: true });
            }

            ApplyNavigationLayout();
        }

        /// <summary>
        /// An auto-hiding pane floats over the thumbnails rather than squeezing them, so the grid
        /// doesn't reflow every time it appears and disappears.
        /// </summary>
        private void ApplyNavigationLayout()
        {
            _suppressNavWidthPersist = true;

            try
            {
                if (AutoHideEnabled)
                {
                    // Match the width the pane had while docked, so switching auto-hide on doesn't
                    // resize it
                    NavigationPanel.Width = GetFloatingNavigationPaneWidth();
                    NavigationPanel.HorizontalAlignment = HorizontalAlignment.Left;
                    Panel.SetZIndex(NavigationPanel, 10);
                    Grid.SetColumnSpan(NavigationPanel, 3);

                    // The thumbnails take the whole width and the pane sits on top of them
                    NavigationThumbnailGrid.ColumnDefinitions[0].Width = new GridLength(0);
                    NavigationThumbnailGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);

                    GridSplitter2.Visibility = Visibility.Collapsed;
                    NavigationPaneEdge.Visibility = Visibility.Visible;
                }
                else
                {
                    NavigationPanel.Width = double.NaN;
                    NavigationPanel.HorizontalAlignment = HorizontalAlignment.Stretch;
                    Panel.SetZIndex(NavigationPanel, 0);
                    Grid.SetColumnSpan(NavigationPanel, 1);

                    GridSplitter2.Visibility = Visibility.Visible;
                    NavigationPaneEdge.Visibility = Visibility.Collapsed;

                    NavigationThumbnailGrid.ColumnDefinitions[0].Width = GetNavigationPaneWidth();
                    NavigationThumbnailGrid.ColumnDefinitions[2].Width = GetGridLength(ServiceLocator.Settings.NavigationThumbnailGridWidth2);
                }
            }
            finally
            {
                _suppressNavWidthPersist = false;
            }
        }

        /// <summary>
        /// The stored navigation pane width, falling back to the default when it is zero. Earlier
        /// builds persisted the collapsed overlay width, so a saved zero has to be recovered from
        /// rather than restored faithfully - it would bring the pane back with no width at all.
        /// </summary>
        private GridLength GetNavigationPaneWidth()
        {
            var width = GetGridLength(ServiceLocator.Settings.NavigationThumbnailGridWidth);

            if (width.Value > 0) return width;

            ServiceLocator.Settings.NavigationThumbnailGridWidth = DefaultNavigationPaneWidth;

            return GetGridLength(DefaultNavigationPaneWidth);
        }

        private const string DefaultNavigationPaneWidth = "*";

        /// <summary>
        /// Pixel width for the floating pane, taken from the last width it had while docked.
        /// </summary>
        private double GetFloatingNavigationPaneWidth()
        {
            var recorded = ServiceLocator.ExtendedSettings.NavigationPaneWidth;

            return recorded > 0 ? recorded : ExtendedSettings.DefaultNavigationPaneWidth;
        }

        /// <summary>
        /// Records the docked width so the floating pane can reuse it. A floating pane is already
        /// sized from this value, and a collapsed one has no width worth keeping.
        /// </summary>
        private void NavigationPanel_OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (AutoHideEnabled) return;
            if (NavigationPanel.Visibility != Visibility.Visible) return;
            if (!(NavigationPanel.ActualWidth > 0)) return;

            ServiceLocator.ExtendedSettings.NavigationPaneWidth = NavigationPanel.ActualWidth;
        }

        private void NavigationPane_OnMouseEnter(object sender, MouseEventArgs e)
        {
            // Cancel a pending hide by replacing the pending callback's effect
            _navigationAutoCollapsed = false;
        }

        /// <summary>
        /// Tracks the pointer over the main window's view bar, which sits immediately left of the
        /// pane. The bar is the route to a hidden pane, so the pane must not hide while the pointer
        /// is on it, and must come back if it is already hidden.
        /// </summary>
        public void SetPointerOverViewBar(bool isOver)
        {
            _pointerOverViewBar = isOver;

            if (isOver)
            {
                RevealNavigationPane();
            }
            else
            {
                // Leaving the bar for anything other than the pane itself should still hide it
                ScheduleNavigationCollapse();
            }
        }

        private void NavigationPane_OnMouseLeave(object sender, MouseEventArgs e)
        {
            ScheduleNavigationCollapse();
        }

        private void ScheduleNavigationCollapse()
        {
            if (!AutoHideEnabled) return;

            // Only ever hide a pane the user actually has switched on
            if (_model.MainModel.Settings is not { NavigationSection.ShowSection: true }) return;

            _debounceCollapseNavigation ??= Utility.Debounce(() => Dispatcher.Invoke(CollapseNavigationForHover), 300);

            _debounceCollapseNavigation();
        }

        private void CollapseNavigationForHover()
        {
            if (!AutoHideEnabled) return;
            if (NavigationPanel.IsMouseOver) return;

            // Moving from the pane onto the view bar, or into the inset between the two, is not
            // moving away from the pane - that is how you reach it. Hiding here would collapse the
            // pane and immediately reveal it again as the pointer carried on.
            if (_pointerOverViewBar || IsPointerInNavigationRevealZone()) return;

            if (_model.MainModel.Settings is not { NavigationSection.ShowSection: true }) return;

            CollapseNavigationPane();
        }

        /// <summary>
        /// Puts the pane into its hidden state. Kept separate from the hover path so startup and
        /// MouseLeave cannot drift apart over what "hidden" means.
        /// </summary>
        private void CollapseNavigationPane()
        {
            _navigationAutoCollapsed = true;

            NavigationPanel.Visibility = Visibility.Collapsed;
        }

        /// <summary>
        /// Brings an auto-hidden navigation pane back when the pointer returns to the left edge.
        /// The pane is not on screen when hidden, so there is nothing else left to hover.
        /// </summary>
        private void MainGrid_OnMouseMove(object sender, MouseEventArgs e)
        {
            if (!AutoHideEnabled) return;

            if (e.GetPosition(MainGrid).X > NavigationRevealZone) return;

            RevealNavigationPane();
        }

        /// <summary>
        /// The page is inset from the view bar, and that inset falls left of the pane. It counts as
        /// beside the pane rather than away from it.
        /// </summary>
        /// <remarks>
        /// Read on demand rather than tracked from MouseMove: the pointer can leave the page through
        /// this strip, and a cached flag would stay set with no further move events to clear it,
        /// leaving the pane stuck open.
        /// </remarks>
        private bool IsPointerInNavigationRevealZone()
        {
            var x = Mouse.GetPosition(MainGrid).X;

            return x >= 0 && x <= NavigationRevealZone;
        }

        /// <summary>
        /// Brings an auto-hidden pane back. Also called from the main window's view bar, which sits
        /// outside this page and so is the first thing the pointer crosses on its way to the edge.
        /// </summary>
        public void RevealNavigationPane()
        {
            if (!_navigationAutoCollapsed) return;
            if (!AutoHideEnabled) return;

            _navigationAutoCollapsed = false;

            NavigationPanel.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// Adds or removes one media type from the filter, leaving the other alone. Checking none
        /// clears UseTypes so the filter stops constraining the type at all, which is what the
        /// Filter window's own checkboxes do and is not the same as checking both.
        /// </summary>
        private void ToggleTypeFilter(string? typeName)
        {
            if (!Enum.TryParse<ImageType>(typeName, out var type)) return;

            var item = _model.Filter.Types.FirstOrDefault(t => t.Value is ImageType value && value == type);

            if (item == null) return;

            item.IsChecked = !item.IsChecked;

            _model.Filter.UseTypes = _model.Filter.Types.Any(t => t.IsChecked);

            SearchImages(null);
        }

        public bool IsNavigationAutoHideEnabled => AutoHideEnabled;

        public void ToggleNavigationAutoHide()
        {
            SetNavigationAutoHide(!AutoHideEnabled);
        }

        public void SetNavigationVisible(bool visible)
        {
            var old = NavigationPanel.Visibility;

            NavigationPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            GridSplitter2.Visibility = visible && !AutoHideEnabled ? Visibility.Visible : Visibility.Collapsed;

            if (NavigationPanel.Visibility == old) return;

            // An overlaying pane leaves the thumbnail columns alone
            if (AutoHideEnabled) return;

            if (visible)
            {
                //NavigationThumbnailGrid.ColumnDefinitions[0].Width = GetGridLength(ServiceLocator.Settings.NavigationThumbnailGridWidth);
                //NavigationThumbnailGrid.ColumnDefinitions[2].Width = new GridLength(0, GridUnitType.Auto);

                NavigationThumbnailGrid.ColumnDefinitions[0].Width = GetNavigationPaneWidth();
                NavigationThumbnailGrid.ColumnDefinitions[2].Width = GetGridLength(ServiceLocator.Settings.NavigationThumbnailGridWidth2);

                var widthDescriptor = DependencyPropertyDescriptor.FromProperty(ColumnDefinition.WidthProperty, typeof(ItemsControl));
                widthDescriptor.AddValueChanged(NavigationThumbnailGrid.ColumnDefinitions[0], NavThumbWidthChanged);
                widthDescriptor.AddValueChanged(NavigationThumbnailGrid.ColumnDefinitions[2], NavThumbWidthChanged2);
            }
            else
            {
                var widthDescriptor = DependencyPropertyDescriptor.FromProperty(ColumnDefinition.WidthProperty, typeof(ItemsControl));
                widthDescriptor.RemoveValueChanged(NavigationThumbnailGrid.ColumnDefinitions[0], NavThumbWidthChanged);
                widthDescriptor.RemoveValueChanged(NavigationThumbnailGrid.ColumnDefinitions[2], NavThumbWidthChanged2);

                NavigationThumbnailGrid.ColumnDefinitions[0].Width = new GridLength(0);
                NavigationThumbnailGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            }
        }

        public void SetPreviewVisible(bool visible)
        {
            PreviewPane.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            GridSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

            if (visible)
            {
                MainGrid.ColumnDefinitions[0].Width = GetGridLength(ServiceLocator.Settings.MainGridWidth);
                MainGrid.ColumnDefinitions[2].Width = GetGridLength(ServiceLocator.Settings.MainGridWidth2);

                var widthDescriptor = DependencyPropertyDescriptor.FromProperty(ColumnDefinition.WidthProperty, typeof(ItemsControl));
                widthDescriptor.AddValueChanged(MainGrid.ColumnDefinitions[0], WidthChanged);
                widthDescriptor.AddValueChanged(MainGrid.ColumnDefinitions[2], WidthChanged2);
            }
            else
            {

                var widthDescriptor = DependencyPropertyDescriptor.FromProperty(ColumnDefinition.WidthProperty, typeof(ItemsControl));
                widthDescriptor.RemoveValueChanged(MainGrid.ColumnDefinitions[0], WidthChanged);
                widthDescriptor.RemoveValueChanged(MainGrid.ColumnDefinitions[2], WidthChanged2);

                MainGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                MainGrid.ColumnDefinitions[2].Width = new GridLength(0);
            }
        }

        public void Update(int id)
        {
            // The results are padded out with empty entries, and the folder separator is one too.
            // All of them sit at id 0, so an id of 0 finds a row here that has no database record
            // behind it.
            if (id <= 0) return;

            var imageData = ServiceLocator.DataStore.GetImage(id);

            if (imageData == null) return;

            var image = _model.Images.FirstOrDefault(i => i.Id == id);

            if (image != null)
            {
                image.NSFW = imageData.NSFW;
                image.Favorite = imageData.Favorite;
                image.Rating = imageData.Rating;
                image.ForDeletion = imageData.ForDeletion;
            }
        }

        private void PreviewPane_OnDrop(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                string?[] files = (string[])e.Data.GetData(DataFormats.FileDrop);
                try
                {
                    var file = files[0];
                    if (file != null)
                    {
                        if ((File.GetAttributes(file) & FileAttributes.Directory) != 0)
                        {
                            return;
                        }
                        LoadPreviewImage(file);
                    }
                }
                catch (Exception exception)
                {
                    Logger.Log(exception);
                    MessageBox.Show(exception.Message, "Error loading image", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }

        }

        public Filter Filter => _model.Filter.AsFilter();

        public void ExtOnKeyUp(object sender, KeyEventArgs e)
        {
            if (Keyboard.Modifiers == ModifierKeys.None)
            {
                if (e.Key == Key.Left)
                {
                    EndNavigateCursor();
                }
                else if (e.Key == Key.Right)
                {
                    EndNavigateCursor();
                }
            }
        }

        public event EventHandler NavigationCompleted;

        public void ExtOnKeyDown(object sender, KeyEventArgs e)
        {
            if (Keyboard.Modifiers == ModifierKeys.None)
            {
                if (e.Key == Key.Left)
                {
                    StartNavigateCursor();
                    NavigateCursorPrevious();
                }
                else if (e.Key == Key.Right)
                {
                    StartNavigateCursor();
                    NavigateCursorNext();
                }
            }
        }


        public void SetPageSize(int pageSize)
        {
            ThumbnailListView.PageSize = pageSize;
        }

        private void DropImagesOnAlbum(object sender, DragEventArgs e)
        {
            var album = (AlbumModel)((FrameworkElement)sender).DataContext;
            _model.MainModel.AddSelectedImagesToAlbum(album);
        }

        public void OpenAlbum(AlbumModel albumModel)
        {
            ServiceLocator.MainModel.CurrentAlbum = albumModel;

            foreach (var album in ServiceLocator.MainModel.Albums)
            {
                album.IsTicked = false;
            }

            albumModel.IsTicked = true;

            var selectedAlbums = ServiceLocator.MainModel.Albums.Where(d => d.IsTicked).ToList();
            ServiceLocator.MainModel.SelectedAlbumsCount = selectedAlbums.Count;
            ServiceLocator.MainModel.HasSelectedAlbums = selectedAlbums.Any();

            SearchImages(null);
        }

        private void RemoveFromAlbum(Album albumModel)
        {
            ServiceLocator.DataStore.RemoveImagesFromAlbum(albumModel.Id, new[] { _model.CurrentImage.Id });
            UpdateImagesInPlace();
        }

        public void ResetLayout()
        {

            MainGrid.ColumnDefinitions[0].Width = new GridLength(5, GridUnitType.Star);
            MainGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);

            NavigationThumbnailGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            NavigationThumbnailGrid.ColumnDefinitions[2].Width = new GridLength(3, GridUnitType.Star);

            PreviewGrid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
            PreviewGrid.RowDefinitions[2].Height = new GridLength(3, GridUnitType.Star);

            ServiceLocator.Settings.MainGridWidth = "5*";
            ServiceLocator.Settings.MainGridWidth2 = "*";
            ServiceLocator.Settings.NavigationThumbnailGridWidth = "*";
            ServiceLocator.Settings.NavigationThumbnailGridWidth2 = "3*";
            ServiceLocator.Settings.PreviewGridHeight = "*";
            ServiceLocator.Settings.PreviewGridHeight2 = "3*";
        }

        public void UpdateImagesInPlace()
        {
            if (_model.Images != null)
            {
                var ids = _model.Images.Select(d => d.Id).ToList();

                var updatedImages = ServiceLocator.DataStore.GetImagesView(ids);

                var imageLookup = _model.Images.Where(d => d is { EntryType: EntryType.File, IsEmpty: false }).ToDictionary(d => d.Id);

                // Album membership has just changed, so the quick album badge can be stale too -
                // removing an image from it through the context menu is one way to get here
                ServiceLocator.AlbumService.RefreshQuickAlbum();

                foreach (var image in updatedImages)
                {
                    if (imageLookup.TryGetValue(image.Id, out var img))
                    {
                        img.AlbumCount = image.AlbumCount;
                        img.IsInQuickAlbum = ServiceLocator.AlbumService.IsInQuickAlbum(img.Id);
                    }
                }
            }

            if (_model.CurrentImage != null)
            {
                _model.CurrentImage.Albums = ServiceLocator.DataStore.GetImageAlbums(_model.CurrentImage.Id);
            }
        }

        public void SetQuery(string queryInputText)
        {
            _model.SearchText = queryInputText;
        }
    }

}
