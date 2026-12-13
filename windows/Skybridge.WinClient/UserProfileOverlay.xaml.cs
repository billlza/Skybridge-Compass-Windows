using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Settings;
using Skybridge.WinClient.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;

namespace Skybridge.WinClient;

public sealed partial class UserProfileOverlay : UserControl
{
    private readonly SettingsStatusText _text = new();
    private ProfileSnapshot? _draft;
    private byte[]? _jpeg;
    private CancellationTokenSource? _operation;

    public UserProfileOverlay()
    {
        InitializeComponent();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (Visibility != Visibility.Visible) Reset();
        });
        Unloaded += (_, _) => Reset();
        DataContextChanged += (_, _) => Reset();
    }

    private SessionViewModel? ViewModel => DataContext as SessionViewModel;

    private void Close()
    {
        if (_operation is not null) return;
        Reset();
        ViewModel?.HideProfileOverlay();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
    private void OnBackdropTapped(object sender, TappedRoutedEventArgs e) => Close();
    private void OnCardTapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;
    private void OnCopyNebulaId(object sender, RoutedEventArgs e) => Copy(ViewModel?.NebulaId);
    private void OnCopyEmail(object sender, RoutedEventArgs e) => Copy(ViewModel?.Email);

    private void Copy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        try
        {
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetText(value);
            Clipboard.SetContent(package);
            Status("AccountCopied");
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            Status("AccountCopyFailed");
        }
    }

    private void Reset()
    {
        _operation?.Cancel();
        _operation = null;
        _draft = null;
        if (_jpeg is not null) CryptographicOperations.ZeroMemory(_jpeg);
        _jpeg = null;
        NewPhoto.Source = null;
        NameEntry.Text = EmailEntry.Text = PhoneEntry.Text = string.Empty;
        Editor.Visibility = ActionHint.Visibility = Visibility.Collapsed;
        EditProfileButton.Visibility = PhotoButton.Visibility = ProfileDetails.Visibility =
            SignOutButton.Visibility = Visibility.Visible;
        SetBusy(false);
    }

    private void SetBusy(bool busy)
    {
        foreach (Control control in new Control[] { NameEntry, EmailEntry, PhoneEntry, SaveProfileButton,
            CancelProfileButton, EditNameButton, EditEmailButton, EditPhoneNumberButton, EditProfileButton,
            PhotoButton, SignOutButton, DismissProfileButton })
            control.IsEnabled = !busy;
    }

    private void Open(ProfileSnapshot snapshot, bool photo)
    {
        _draft = snapshot;
        NameEntry.Text = snapshot.Name;
        EmailEntry.Text = snapshot.Email;
        PhoneEntry.Text = snapshot.Phone;
        ContactFields.Visibility = photo ? Visibility.Collapsed : Visibility.Visible;
        PhotoFields.Visibility = photo ? Visibility.Visible : Visibility.Collapsed;
        EditProfileButton.Visibility = PhotoButton.Visibility = ProfileDetails.Visibility =
            ActionHint.Visibility = SignOutButton.Visibility = Visibility.Collapsed;
        Editor.Visibility = Visibility.Visible;
    }

    private void OnEdit(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || _draft is not null) return;
        if (ViewModel?.AccountSession.OpenProfile() is not { } snapshot)
        {
            Status("AccountResultSessionChanged");
            return;
        }
        Open(snapshot, false);
        var field = ((sender as Button)?.Tag as string) switch
        {
            "Email" => EmailEntry,
            "PhoneNumber" => PhoneEntry,
            _ => NameEntry
        };
        field.Focus(FocusState.Programmatic);
        field.SelectAll();
        field.StartBringIntoView();
    }

    private async void OnChoosePhoto(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || _draft is not null) return;
        if (ViewModel?.AccountSession.OpenProfile() is not { } snapshot)
        {
            Status("AccountResultSessionChanged");
            return;
        }

        using var operation = new CancellationTokenSource();
        _operation = operation;
        SetBusy(true);
        ActionHint.Visibility = Visibility.Collapsed;
        byte[]? encoded = null;
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            foreach (var extension in new[] { ".png", ".jpg", ".jpeg" }) picker.FileTypeFilter.Add(extension);
            var item = await picker.PickSingleFileAsync().AsTask(operation.Token);
            if (item is null || operation.IsCancellationRequested) return;
            encoded = await ProfilePhoto.EncodeAsync(item.Path, ProfileChange.MaxPhotoBytes, operation.Token);
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(encoded);
                if (await writer.StoreAsync().AsTask(operation.Token) != encoded.Length) throw new IOException("Photo write failed.");
                writer.DetachStream();
            }
            stream.Seek(0);
            var image = new BitmapImage();
            await image.SetSourceAsync(stream).AsTask(operation.Token);
            if (operation.IsCancellationRequested) return;
            if (!ReferenceEquals(snapshot.Owner, ViewModel?.AccountSession.OpenProfile()?.Owner))
            {
                Status("AccountResultSessionChanged");
                return;
            }
            NewPhoto.Source = image;
            _jpeg = encoded;
            encoded = null;
            Open(snapshot, true);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (error is COMException or IOException or InvalidDataException or
            UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            if (!operation.IsCancellationRequested) Status("AccountPhotoFailed");
        }
        finally
        {
            if (encoded is not null) CryptographicOperations.ZeroMemory(encoded);
            if (ReferenceEquals(_operation, operation))
            {
                _operation = null;
                SetBusy(false);
                if (_jpeg is not null) SaveProfileButton.Focus(FocusState.Programmatic);
            }
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (_operation is not null) return;
        Reset();
        EditProfileButton.Focus(FocusState.Programmatic);
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || _draft is null || ViewModel is not { } model) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        SetBusy(true);
        Status("AccountSaving");
        try
        {
            var result = await model.AccountSession.SaveProfileAsync(_draft, NameEntry.Text,
                EmailEntry.Text, PhoneEntry.Text, _jpeg, operation.Token);
            if (operation.IsCancellationRequested) return;
            if (result is not (ProfileStatus.Invalid or ProfileStatus.Unchanged or ProfileStatus.Rejected))
            {
                _operation = null;
                Reset();
            }
            Status("AccountResult" + result);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            if (ReferenceEquals(_operation, operation))
            {
                _operation = null;
                SetBusy(false);
            }
        }
    }

    private void Status(string key)
    {
        ActionHint.Text = _text[key];
        ActionHint.Visibility = Visibility.Visible;
        ActionHint.StartBringIntoView();
    }

    private void OnSignOut(object sender, RoutedEventArgs e)
    {
        if (_operation is not null) return;
        var vm = ViewModel;
        Close();
        if (vm?.SignOutCommand?.CanExecute(null) == true) vm.SignOutCommand.Execute(null);
    }
}
