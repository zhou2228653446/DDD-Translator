#nullable enable
using System;
using System.Collections.Generic;
using System.Windows;
using Rectangle = System.Drawing.Rectangle;

namespace MisakaTranslator_WPF
{
    public sealed class SnipHistoryEntry
    {
        public Rectangle VirtualBounds { get; set; }
        public Rect SelectionDip { get; set; }
        public double CornerRadius { get; set; }
    }

    /// <summary>
    /// 截图选区历史记录管理器（支持 , / . 回溯历史选区与圆角配置）
    /// </summary>
    public static class SnipHistoryManager
    {
        private const int MaxEntries = 16;
        private static readonly List<SnipHistoryEntry> _entries = new List<SnipHistoryEntry>();

        public static int Count => _entries.Count;

        public static void Record(Rectangle virtualBounds, Rect selectionDip, double cornerRadius)
        {
            if (selectionDip.Width < 4 || selectionDip.Height < 4) return;
            _entries.Add(new SnipHistoryEntry
            {
                VirtualBounds = virtualBounds,
                SelectionDip = selectionDip,
                CornerRadius = cornerRadius
            });
            if (_entries.Count > MaxEntries)
                _entries.RemoveAt(0);
        }

        public static SnipHistoryEntry? GetAt(int index)
        {
            if (index < 0 || index >= _entries.Count) return null;
            return _entries[index];
        }
    }

    /// <summary>
    /// 多贴图协同管理器：Ctrl 多选、同步拖拽、批量对齐/平铺整理、透明度与 Solo 独显模式
    /// </summary>
    public static class PinGroupManager
    {
        private static readonly List<PinWindow> _allPins = new List<PinWindow>();
        private static readonly HashSet<PinWindow> _selectedPins = new HashSet<PinWindow>();
        private static readonly HashSet<PinWindow> _soloHiddenPins = new HashSet<PinWindow>();
        private static bool _isSoloActive;
        private static bool _isSyncingMove;

        public static int TotalCount => _allPins.Count;
        public static int SelectedCount => _selectedPins.Count;
        public static bool IsSoloActive => _isSoloActive;

        public static void Register(PinWindow pin)
        {
            if (!_allPins.Contains(pin))
                _allPins.Add(pin);
        }

        public static void Unregister(PinWindow pin)
        {
            _allPins.Remove(pin);
            _selectedPins.Remove(pin);
            _soloHiddenPins.Remove(pin);
            if (_allPins.Count == 0)
                _isSoloActive = false;
        }

        public static bool IsSelected(PinWindow pin) => _selectedPins.Contains(pin);

        public static void HandlePinInteraction(PinWindow pin, bool ctrlHeld)
        {
            if (ctrlHeld)
            {
                if (_selectedPins.Contains(pin))
                    _selectedPins.Remove(pin);
                else
                    _selectedPins.Add(pin);
                RefreshSelectionVisuals();
                return;
            }

            if (_selectedPins.Count > 1 && _selectedPins.Contains(pin))
                return; // 保留多选组，便于整体拖拽

            if (_selectedPins.Count > 0)
            {
                _selectedPins.Clear();
                RefreshSelectionVisuals();
            }
        }

        public static int SelectAllVisible()
        {
            _selectedPins.Clear();
            foreach (var p in _allPins)
            {
                if (p.Visibility == Visibility.Visible)
                    _selectedPins.Add(p);
            }
            RefreshSelectionVisuals();
            return _selectedPins.Count;
        }

        public static void ClearSelection()
        {
            if (_selectedPins.Count == 0) return;
            _selectedPins.Clear();
            RefreshSelectionVisuals();
        }

        private static void RefreshSelectionVisuals()
        {
            foreach (var p in _allPins)
                p.SetGroupSelectedState(_selectedPins.Contains(p));
        }

        public static void SyncMoveDelta(PinWindow leader, double dx, double dy)
        {
            if (_isSyncingMove || (Math.Abs(dx) < 0.01 && Math.Abs(dy) < 0.01))
                return;
            if (_selectedPins.Count <= 1 || !_selectedPins.Contains(leader))
                return;

            _isSyncingMove = true;
            try
            {
                foreach (var p in _selectedPins)
                {
                    if (ReferenceEquals(p, leader) || p.Visibility != Visibility.Visible) continue;
                    p.ApplySyncedPositionDelta(dx, dy);
                }
            }
            finally
            {
                _isSyncingMove = false;
            }
        }

        private static List<PinWindow> GetTargetGroup(PinWindow fallback)
        {
            if (_selectedPins.Count >= 1)
                return new List<PinWindow>(_selectedPins);
            return new List<PinWindow> { fallback };
        }

        private static void MovePinSilently(PinWindow p, double newLeft, double newTop)
        {
            p.ApplySyncedPositionDelta(newLeft - p.Left, newTop - p.Top);
        }

        public static int AlignLeft(PinWindow current)
        {
            var targets = GetTargetGroup(current);
            if (targets.Count < 2) return targets.Count;
            double anchorLeft = double.MaxValue;
            foreach (var p in targets) anchorLeft = Math.Min(anchorLeft, p.Left);
            _isSyncingMove = true;
            try
            {
                foreach (var p in targets) MovePinSilently(p, anchorLeft, p.Top);
            }
            finally { _isSyncingMove = false; }
            return targets.Count;
        }

        public static int AlignTop(PinWindow current)
        {
            var targets = GetTargetGroup(current);
            if (targets.Count < 2) return targets.Count;
            double anchorTop = double.MaxValue;
            foreach (var p in targets) anchorTop = Math.Min(anchorTop, p.Top);
            _isSyncingMove = true;
            try
            {
                foreach (var p in targets) MovePinSilently(p, p.Left, anchorTop);
            }
            finally { _isSyncingMove = false; }
            return targets.Count;
        }

        public static int DistributeHorizontally(PinWindow current)
        {
            var targets = GetTargetGroup(current);
            if (targets.Count < 2) return targets.Count;
            targets.Sort((a, b) => a.Left.CompareTo(b.Left));
            double curX = targets[0].Left;
            double baseY = targets[0].Top;
            _isSyncingMove = true;
            try
            {
                foreach (var p in targets)
                {
                    MovePinSilently(p, curX, baseY);
                    curX += (p.ActualWidth > 10 ? p.ActualWidth : p.Width) + 8;
                }
            }
            finally { _isSyncingMove = false; }
            return targets.Count;
        }

        public static int TileAllInGrid()
        {
            var visible = _allPins.FindAll(p => p.Visibility == Visibility.Visible);
            if (visible.Count == 0) return 0;

            var work = SystemParameters.WorkArea;
            double startX = work.Left + 24;
            double curX = startX;
            double curY = work.Top + 24;
            double rowMaxH = 0;

            _isSyncingMove = true;
            try
            {
                foreach (var p in visible)
                {
                    double w = p.ActualWidth > 10 ? p.ActualWidth : p.Width;
                    double h = p.ActualHeight > 10 ? p.ActualHeight : p.Height;
                    if (curX > startX && curX + w > work.Right - 24)
                    {
                        curX = startX;
                        curY += rowMaxH + 10;
                        rowMaxH = 0;
                    }
                    MovePinSilently(p, curX, curY);
                    curX += w + 10;
                    rowMaxH = Math.Max(rowMaxH, h);
                }
            }
            finally { _isSyncingMove = false; }
            return visible.Count;
        }

        public static int BatchSetOpacity(PinWindow current, double opacity)
        {
            var targets = GetTargetGroup(current);
            foreach (var p in targets)
                p.Opacity = opacity;
            return targets.Count;
        }

        public static int BatchClose(PinWindow current)
        {
            var targets = GetTargetGroup(current);
            foreach (var p in targets)
                p.Close();
            return targets.Count;
        }

        /// <summary>
        /// Solo 独显模式：仅保留当前/所选贴图，临时隐藏其余贴图；再次触发时全部无损恢复
        /// </summary>
        public static bool ToggleSolo(PinWindow current, out int affectedCount)
        {
            if (_isSoloActive)
            {
                affectedCount = RestoreHiddenPins();
                return false;
            }

            var keep = new HashSet<PinWindow>(GetTargetGroup(current));
            _soloHiddenPins.Clear();
            foreach (var p in _allPins)
            {
                if (!keep.Contains(p) && p.Visibility == Visibility.Visible)
                {
                    p.Hide();
                    _soloHiddenPins.Add(p);
                }
            }

            if (_soloHiddenPins.Count == 0)
            {
                affectedCount = 0;
                return false;
            }

            _isSoloActive = true;
            affectedCount = _soloHiddenPins.Count;
            return true;
        }

        public static int RestoreHiddenPins()
        {
            int count = _soloHiddenPins.Count;
            foreach (var p in _soloHiddenPins)
            {
                p.Show();
            }
            _soloHiddenPins.Clear();
            _isSoloActive = false;
            return count;
        }
    }
}
