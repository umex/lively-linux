using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using lively.Helpers;
using lively.Models;
using Microsoft.Extensions.DependencyInjection;

namespace lively.Views.Pages
{
    public partial class LibraryPage : UserControl
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        private static readonly string[] VideoPatterns = ["*.mp4", "*.webm", "*.mkv", "*.mov", "*.m4v", "*.avi"];
        private static readonly string[] WebPatterns = ["*.html", "*.htm"];

        private static readonly string[] PackagePatterns = ["*.zip"];

        private static readonly FilePickerFileType WallpaperFiles = new("Wallpapers")
        {
            Patterns = [.. VideoPatterns, .. WebPatterns, .. PackagePatterns],
            MimeTypes = ["video/*", "text/html", "application/zip"],
        };

        private static readonly FilePickerFileType VideoFiles = new("Videos")
        {
            Patterns = VideoPatterns,
            MimeTypes = ["video/*"],
        };

        private static readonly FilePickerFileType WebPageFiles = new("Web pages")
        {
            Patterns = WebPatterns,
            MimeTypes = ["text/html"],
        };

        private static readonly FilePickerFileType PackageFiles = new("Lively wallpaper packages")
        {
            Patterns = PackagePatterns,
            MimeTypes = ["application/zip"],
        };

        private LibraryViewModel? subscribed;

        public LibraryPage()
        {
            InitializeComponent();
            DragDrop.AddDragEnterHandler(DropArea, OnDragOver);
            DragDrop.AddDragOverHandler(DropArea, OnDragOver);
            DragDrop.AddDragLeaveHandler(DropArea, OnDragLeave);
            DragDrop.AddDropHandler(DropArea, OnDrop);
            if (!Design.IsDesignMode)
            {
                DataContext = App.Services.GetRequiredService<LibraryViewModel>();
            }
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            Subscribe(DataContext as LibraryViewModel);
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            Subscribe(null);
            base.OnDetachedFromVisualTree(e);
        }

        protected override void OnDataContextChanged(EventArgs e)
        {
            base.OnDataContextChanged(e);
            if (subscribed != null)
            {
                Subscribe(DataContext as LibraryViewModel);
            }
        }

        // The view model is a singleton that outlives the page: unsubscribe when the page leaves the tree.
        private void Subscribe(LibraryViewModel? vm)
        {
            if (subscribed != null)
            {
                subscribed.UrlAdded -= OnUrlAdded;
            }
            subscribed = vm;
            if (vm != null)
            {
                vm.UrlAdded += OnUrlAdded;
            }
        }

        private void OnUrlAdded(object? sender, EventArgs e) => AddUrlButton.Flyout?.Hide();

        private void OnAddUrlFlyoutOpened(object? sender, EventArgs e)
        {
            UrlBox.Focus();
            UrlBox.SelectAll();
        }

        private void OnUrlBoxKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && DataContext is LibraryViewModel vm && vm.AddUrlCommand.CanExecute(null))
            {
                e.Handled = true;
                // AddUrlAsync reports its own errors in the status line.
                vm.AddUrlCommand.Execute(null);
            }
        }

        private async void OnImportFilesClick(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not LibraryViewModel vm || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
            {
                return;
            }
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import wallpapers",
                AllowMultiple = true,
                FileTypeFilter = [WallpaperFiles, VideoFiles, WebPageFiles, PackageFiles, FilePickerFileTypes.All],
            });
            var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
            // ImportFilesAsync reports its own errors in the status line.
            await vm.ImportFilesAsync(paths);
        }

        private async void OnImportFolderClick(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not LibraryViewModel vm || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
            {
                return;
            }
            var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Import web page folder",
                AllowMultiple = true,
            });
            var paths = folders.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
            await vm.ImportFilesAsync(paths);
        }

        #region drag and drop

        private static bool CanImport(DragEventArgs e) =>
            e.DataTransfer.Contains(DataFormat.File) || e.DataTransfer.Contains(DataFormat.Text);

        private void OnDragOver(object? sender, DragEventArgs e)
        {
            var accept = DataContext is LibraryViewModel { IsCoreAvailable: true } && CanImport(e);
            e.DragEffects = accept ? DragDropEffects.Copy : DragDropEffects.None;
            DropOverlay.IsVisible = accept;
            e.Handled = true;
        }

        private void OnDragLeave(object? sender, DragEventArgs e)
        {
            DropOverlay.IsVisible = false;
        }

        private async void OnDrop(object? sender, DragEventArgs e)
        {
            DropOverlay.IsVisible = false;
            e.Handled = true;
            if (DataContext is not LibraryViewModel vm)
            {
                return;
            }
            try
            {
                // Read before the first await: the data is only valid during the event.
                var paths = (e.DataTransfer.TryGetFiles() ?? []).Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
                var text = e.DataTransfer.Contains(DataFormat.Text) ? e.DataTransfer.TryGetText() : null;
                // ImportDroppedAsync reports the import's own errors in the status line.
                await vm.ImportDroppedAsync(FileUris.DropTargets(paths, text));
            }
            catch (Exception ex)
            {
                ReportFailure(vm, "Could not import what was dropped", ex);
            }
        }

        /// <summary>Logs an unexpected failure of an event handler and shows it in the status line.</summary>
        private static void ReportFailure(LibraryViewModel vm, string what, Exception e)
        {
            Logger.Error($"{what}: {e}");
            vm.StatusMessage = $"{what}: {e.Message}";
        }

        #endregion //drag and drop

        #region context menu

        /// <summary>The tile of <paramref name="item"/>, the list when it is not realised.</summary>
        private Control TileOf(LibraryModel item) => LibraryList.ContainerFromItem(item) as Control ?? LibraryList;

        /// <summary>Opens a flyout of the resources at the item's tile, with <paramref name="content"/> as its content's DataContext.</summary>
        private void ShowFlyout(string key, LibraryModel item, object content)
        {
            if (Resources[key] is not Flyout flyout)
            {
                return;
            }
            if (flyout.Content is Control control)
            {
                control.DataContext = content;
            }
            // After the context menu has closed, so that its closing does not dismiss the flyout.
            Dispatcher.UIThread.Post(() => flyout.ShowAt(TileOf(item)));
        }

        private void OnAboutClick(object? sender, RoutedEventArgs e)
        {
            if (DataContext is LibraryViewModel { SelectedItem: { } item })
            {
                ShowFlyout("AboutFlyout", item, WallpaperDetails.From(item));
            }
        }

        private void OnDeleteClick(object? sender, RoutedEventArgs e)
        {
            if (DataContext is LibraryViewModel { SelectedItem: { } item })
            {
                ShowFlyout("DeleteFlyout", item, item);
            }
        }

        private void OnCancelDeleteClick(object? sender, RoutedEventArgs e)
        {
            (Resources["DeleteFlyout"] as Flyout)?.Hide();
        }

        private async void OnConfirmDeleteClick(object? sender, RoutedEventArgs e)
        {
            (Resources["DeleteFlyout"] as Flyout)?.Hide();
            if (DataContext is LibraryViewModel vm && (sender as Control)?.DataContext is LibraryModel item)
            {
                try
                {
                    // DeleteWallpaper reports the core's errors in the status line; the tile goes on WallpaperDeleted.
                    await vm.DeleteWallpaperCommand.ExecuteAsync(item);
                }
                catch (Exception ex)
                {
                    ReportFailure(vm, $"Could not delete \"{item.Title}\"", ex);
                }
            }
        }

        private async void OnExportClick(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not LibraryViewModel { SelectedItem: { } item } vm
                || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
            {
                return;
            }
            try
            {
                var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "Export Lively .zip",
                    SuggestedFileName = LibraryViewModel.ExportFileName(item),
                    DefaultExtension = "zip",
                    FileTypeChoices = [PackageFiles],
                    ShowOverwritePrompt = true,
                });
                var path = file?.TryGetLocalPath();
                if (path == null)
                {
                    return;
                }
                // ExportWallpaperAsync reports the core's errors in the status line.
                await vm.ExportWallpaperAsync(item, path);
            }
            catch (Exception ex)
            {
                ReportFailure(vm, $"Could not export \"{item.Title}\"", ex);
            }
        }

        #endregion //context menu
    }
}
