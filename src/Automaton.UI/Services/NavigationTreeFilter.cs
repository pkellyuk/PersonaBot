using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using Automaton.UI.Models;

namespace Automaton.UI.Services;

/// <summary>Transient visibility/expansion only. Source items, selection and persisted layout stay intact.</summary>
public sealed class NavigationTreeFilter : IDisposable
{
    private readonly ObservableCollection<MenuItemModel> _roots;
    private readonly HashSet<MenuItemModel> _subscribed = new();
    private string _text = string.Empty;
    private bool _queued;
    private bool _disposed;

    public NavigationTreeFilter(ObservableCollection<MenuItemModel> roots)
    {
        _roots = roots;
        _roots.CollectionChanged += OnTreeChanged;
        Refresh();
    }

    public string Text
    {
        get => _text;
        set
        {
            var text = value?.Trim() ?? string.Empty;
            if (string.Equals(_text, text, StringComparison.Ordinal))
            {
                return;
            }

            _text = text;
            Apply();
        }
    }

    private void OnTreeChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueRefresh();

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_text.Length > 0 && e.PropertyName is nameof(MenuItemModel.Label) or nameof(MenuItemModel.FolderName))
        {
            QueueRefresh();
        }
    }

    private void QueueRefresh()
    {
        if (_queued || _disposed)
        {
            return;
        }

        _queued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _queued = false;
            if (!_disposed)
            {
                Refresh();
            }
        }, DispatcherPriority.Background);
    }

    private void Refresh()
    {
        foreach (var item in _subscribed)
        {
            item.PropertyChanged -= OnItemChanged;
            item.Children.CollectionChanged -= OnTreeChanged;
        }

        _subscribed.Clear();
        Subscribe(_roots);
        Apply();
    }

    private void Subscribe(IEnumerable<MenuItemModel> items)
    {
        foreach (var item in items)
        {
            _subscribed.Add(item);
            item.PropertyChanged += OnItemChanged;
            item.Children.CollectionChanged += OnTreeChanged;
            Subscribe(item.Children);
        }
    }

    private void Apply()
    {
        foreach (var root in _roots)
        {
            Apply(root, false);
        }
    }

    private bool Apply(MenuItemModel item, bool ancestorMatches)
    {
        var active = _text.Length > 0;
        var matches = active && (item.Label.Contains(_text, StringComparison.OrdinalIgnoreCase)
            || item.FolderName.Contains(_text, StringComparison.OrdinalIgnoreCase));
        var childMatches = false;
        foreach (var child in item.Children)
        {
            childMatches |= Apply(child, ancestorMatches || matches);
        }

        var visible = !active || matches || ancestorMatches || childMatches;
        var expand = active && (matches || (!ancestorMatches && childMatches));
        item.SetNavigationFilter(active, visible, expand || item.IsExpanded);
        return visible;
    }

    public void Dispose()
    {
        _disposed = true;
        _roots.CollectionChanged -= OnTreeChanged;
        foreach (var item in _subscribed)
        {
            item.PropertyChanged -= OnItemChanged;
            item.Children.CollectionChanged -= OnTreeChanged;
            item.SetNavigationFilter(false, true, item.IsExpanded);
        }

        _subscribed.Clear();
    }
}
