using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;

namespace Skybridge.WinClient.Services;

public sealed record WorkspaceNotification(string Title, string Detail, string Glyph, DateTimeOffset CreatedAt, bool IsTransfer)
{
    public string TimeText => CreatedAt.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
}

// Owned by the application window. All producers dispatch onto that window's UI
// thread, so the list, badge and popup share one ordered event history.
public sealed class WorkspaceNotificationCenter : ITopBarNotificationCenterClient, INotifyPropertyChanged
{
    public const int Capacity = 100;
    private readonly Action _open;
    private readonly ObservableCollection<WorkspaceNotification> _items = [];
    // Each completion is a distinct immutable object. Keep its observation as
    // long as a queued UI callback can still carry it, without retaining files
    // or paths after the window and all snapshots release the object.
    private readonly object _seenMarker = new();
    private readonly ConditionalWeakTable<FileTransferHistoryItem, object> _observedTransfers = new();
    private int _unreadCount;
    private bool _isOpen;

    public WorkspaceNotificationCenter(Action open)
    {
        _open = open ?? throw new ArgumentNullException(nameof(open));
        Items = new(_items);
    }

    public ReadOnlyObservableCollection<WorkspaceNotification> Items { get; }
    public int UnreadCount => _unreadCount;
    public bool IsEmpty => _items.Count == 0;
    public string CurrentStatus => _unreadCount.ToString(CultureInfo.InvariantCulture);
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<WorkspaceNotification>? NotificationAdded;

    public bool CanOpenNotifications() => true;
    public TopBarWorkspaceActionResult OpenNotifications()
    {
        _open();
        return new(CurrentStatus, "Notification center opened");
    }

    public void SetOpen(bool open)
    {
        _isOpen = open;
        if (open) _unreadCount = 0;
        Notify();
    }

    public void Clear()
    {
        _items.Clear();
        _unreadCount = 0;
        // Clearing the visible list must not rearm already delivered events.
        Notify();
    }

    public void Add(string title, string detail, string glyph, bool isTransfer = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        var item = new WorkspaceNotification(title, detail, glyph, DateTimeOffset.UtcNow, isTransfer);
        _items.Insert(0, item);
        if (_items.Count > Capacity) _items.RemoveAt(_items.Count - 1);
        if (!_isOpen) _unreadCount = Math.Min(Capacity, _unreadCount + 1);
        Notify();
        NotificationAdded?.Invoke(item);
    }

    public void ObserveTransfers(IReadOnlyList<FileTransferHistoryItem> history, Func<string, string> text, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(history);
        foreach (var item in history.Take(Capacity).Reverse())
            ObserveTransfer(item, text, enabled);
    }

    internal void ObserveTransfer(FileTransferHistoryItem item, Func<string, string> text, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(text);
        var key = item.Result switch
        {
            "Sent" => "NotificationsTransferSent",
            "Received" => "NotificationsTransferReceived",
            "Failed" => "NotificationsTransferFailed",
            _ => throw new InvalidOperationException("Unknown terminal file-transfer notification state.")
        };
        // Record muted completions as well. An older delivery may omit a newer
        // item, but cannot forget it or replay it after a preference change.
        if (!_observedTransfers.TryAdd(item, _seenMarker) || !enabled) return;
        Add(text(key), item.Name + "\n" + item.Detail, item.Result == "Failed" ? "\uEA39" : "\uE73E", isTransfer: true);
    }

    private void Notify()
    {
        PropertyChanged?.Invoke(this, new(nameof(UnreadCount)));
        PropertyChanged?.Invoke(this, new(nameof(IsEmpty)));
    }
}
