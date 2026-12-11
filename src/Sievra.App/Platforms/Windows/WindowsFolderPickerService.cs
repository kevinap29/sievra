using Sievra.Contracts.Platform;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Sievra.App.Platforms.Windows;

public sealed class WindowsFolderPickerService : IFolderPickerService
{
    public Task<string?> PickFolderAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        return MainThread.InvokeOnMainThreadAsync(async () =>
        {
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.ComputerFolder,
                ViewMode = PickerViewMode.List
            };
            picker.FileTypeFilter.Add("*");

            var nativeWindow = Application.Current?.Windows
                .FirstOrDefault()?
                .Handler?
                .PlatformView as Microsoft.UI.Xaml.Window;

            if (nativeWindow is null)
            {
                return null;
            }

            var hwnd = WindowNative.GetWindowHandle(nativeWindow);
            InitializeWithWindow.Initialize(picker, hwnd);

            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        });
    }
}
