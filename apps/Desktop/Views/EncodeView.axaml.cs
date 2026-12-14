using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DuplicateVideoRemover.Desktop.ViewModels;

namespace DuplicateVideoRemover.Desktop.Views;

public partial class EncodeView : UserControl
{
    private int lastEndIndex = -1;
    private double lastEndOffset = double.NaN;

    public EncodeView()
    {
        InitializeComponent();
        List.AddHandler(KeyDownEvent, List_KeyDown, RoutingStrategies.Tunnel);
        DataContextChanged += (_, _) =>
        {
            if (DataContext is EncodeViewModel vm)
                vm.OpenFolder = async folder =>
                {
                    var top = TopLevel.GetTopLevel(this);
                    if (top != null) await top.Launcher.LaunchUriAsync(new System.Uri(Path.GetFullPath(folder)));
                };
            if (DataContext is EncodeViewModel picker)
                picker.PickFolder = async () =>
                {
                    var top = TopLevel.GetTopLevel(this);
                    if (top == null) return null;
                    var result = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose a folder to hide", AllowMultiple = false });
                    return result.FirstOrDefault()?.TryGetLocalPath();
                };
            if (DataContext is EncodeViewModel model)
                model.CopyText = async text =>
                {
                    var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                    if (clipboard == null) return false;
                    await clipboard.SetTextAsync(text);
                    return true;
                };
            if (DataContext is EncodeViewModel scroller)
                scroller.PreserveScroll = () => CaptureScrollAnchor(scroller);
        };
    }

    // Click picks or unpicks a video; Shift-click picks (or unpicks) everything since the last click
    private void Row_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: EncodeRow row } && DataContext is EncodeViewModel vm
            && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            List.Focus();
            vm.RowClicked(row, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            e.Handled = true;
        }
    }

    // Arrow Up/Down, PageUp/PageDown scroll the list; End jumps to the next unselected item
    private void List_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.End)
        {
            JumpToNextUnselected();
            e.Handled = true;
            return;
        }
        if (e.Key is not (Key.Up or Key.Down or Key.PageUp or Key.PageDown)) return;
        if (List.FindDescendantOfType<ScrollViewer>() is not ScrollViewer sv) return;
        double row = List.ItemCount > 0 ? Math.Clamp(sv.Extent.Height / List.ItemCount, 40, 140) : 80;
        double page = Math.Max(row, sv.Viewport.Height - row);
        double delta = e.Key switch
        {
            Key.Up => -row,
            Key.Down => row,
            Key.PageUp => -page,
            Key.PageDown => page,
            _ => 0,
        };
        double max = Math.Max(0, sv.Extent.Height - sv.Viewport.Height);
        sv.Offset = new Vector(sv.Offset.X, Math.Clamp(sv.Offset.Y + delta, 0, max));
        e.Handled = true;
    }

    private void JumpToNextUnselected()
    {
        if (DataContext is not EncodeViewModel vm || vm.Rows.Count == 0) return;
        if (List.FindDescendantOfType<ScrollViewer>() is not ScrollViewer sv) return;
        int start = !double.IsNaN(lastEndOffset) && Math.Abs(sv.Offset.Y - lastEndOffset) < 2 && lastEndIndex >= 0
            ? lastEndIndex + 1
            : FirstVisibleIndex(sv) + 1;
        int target = -1;
        for (int i = Math.Max(0, start); i < vm.Rows.Count; i++)
        {
            if (!vm.Rows[i].IsPicked && !vm.Rows[i].IsQueued) { target = i; break; }
        }
        if (target < 0) return;
        List.ScrollIntoView(target);
        if (List.ContainerFromIndex(target) is Control item && item.TranslatePoint(new Point(0, 0), sv) is Point p)
            sv.Offset = new Vector(sv.Offset.X, Math.Clamp(sv.Offset.Y + p.Y, 0, Math.Max(0, sv.Extent.Height - sv.Viewport.Height)));
        lastEndIndex = target;
        lastEndOffset = sv.Offset.Y;
    }

    private int FirstVisibleIndex(ScrollViewer sv)
    {
        int best = int.MaxValue;
        foreach (var c in List.GetRealizedContainers())
        {
            if (c.TranslatePoint(new Point(0, 0), sv) is Point p && p.Y + c.Bounds.Height > 4)
            {
                int idx = List.IndexFromContainer(c);
                if (idx >= 0 && idx < best) best = idx;
            }
        }
        if (best != int.MaxValue) return best;
        double row = List.ItemCount > 0 ? Math.Clamp(sv.Extent.Height / List.ItemCount, 40, 140) : 80;
        return Math.Clamp((int)Math.Floor(sv.Offset.Y / row), 0, Math.Max(0, List.ItemCount - 1));
    }

    private Action? CaptureScrollAnchor(EncodeViewModel vm)
    {
        if (vm.Rows.Count == 0 || List.FindDescendantOfType<ScrollViewer>() is not ScrollViewer sv) return null;
        var visible = new List<(EncodeRow row, double y)>();
        int lastIdx = -1;
        foreach (var c in List.GetRealizedContainers())
        {
            if (c.DataContext is not EncodeRow r) continue;
            if (c.TranslatePoint(new Point(0, 0), sv) is not Point p) continue;
            if (p.Y + c.Bounds.Height <= 0 || p.Y >= sv.Viewport.Height) continue;
            int idx = List.IndexFromContainer(c);
            if (idx > lastIdx) lastIdx = idx;
            visible.Add((r, p.Y));
        }
        if (visible.Count == 0) return null;
        visible.Sort((a, b) => a.y.CompareTo(b.y));
        var snapshot = vm.Rows.ToList();
        double savedOffset = sv.Offset.Y;

        return () => Dispatcher.UIThread.Post(() =>
        {
            if (vm.Rows.Count == 0) return;
            var remaining = vm.Rows.ToHashSet();
            EncodeRow? anchor = null;
            double targetY = 0;

            foreach (var (r, y) in visible)
            {
                if (y >= 0 && remaining.Contains(r)) { anchor = r; targetY = y; break; }
            }
            if (anchor == null)
            {
                foreach (var (r, y) in visible)
                {
                    if (remaining.Contains(r)) { anchor = r; targetY = y; break; }
                }
            }
            if (anchor == null && lastIdx >= 0)
            {
                for (int i = lastIdx + 1; i < snapshot.Count; i++)
                {
                    if (remaining.Contains(snapshot[i])) { anchor = snapshot[i]; targetY = 0; break; }
                }
            }
            if (anchor == null)
            {
                double max = Math.Max(0, sv.Extent.Height - sv.Viewport.Height);
                sv.Offset = new Vector(sv.Offset.X, Math.Clamp(savedOffset, 0, max));
                return;
            }

            int idx = vm.Rows.IndexOf(anchor);
            if (idx < 0) return;
            List.ScrollIntoView(idx);
            if (List.ContainerFromIndex(idx) is Control item && item.TranslatePoint(new Point(0, 0), sv) is Point p)
            {
                double max = Math.Max(0, sv.Extent.Height - sv.Viewport.Height);
                sv.Offset = new Vector(sv.Offset.X, Math.Clamp(sv.Offset.Y + (p.Y - targetY), 0, max));
            }
        }, DispatcherPriority.Loaded);
    }
}
