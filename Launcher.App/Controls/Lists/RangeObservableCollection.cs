/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, version 3.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 *
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Launcher.App.Controls;

/// <summary>
/// 支持批量范围增删与替换的 ObservableCollection，避免大目录展开/收起时逐条触发 WPF 集合通知和数组移位。
/// </summary>
internal sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    private static readonly PropertyChangedEventArgs CountChangedArgs = new(nameof(Count));
    private static readonly PropertyChangedEventArgs IndexerChangedArgs = new("Item[]");
    private static readonly NotifyCollectionChangedEventArgs ResetChangedArgs = new(NotifyCollectionChangedAction.Reset);

    public void InsertRange(int index, IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
            return;

        if (items.Count == 1)
        {
            Insert(index, items[0]);
            return;
        }

        CheckReentrancy();
        if (Items is List<T> list)
        {
            list.InsertRange(index, items);
        }
        else
        {
            for (var i = 0; i < items.Count; i++)
                Items.Insert(index + i, items[i]);
        }

        RaiseReset();
    }

    public void RemoveRange(int index, int count)
    {
        if (count <= 0)
            return;

        if (count == 1)
        {
            RemoveAt(index);
            return;
        }

        CheckReentrancy();
        if (Items is List<T> list)
        {
            list.RemoveRange(index, count);
        }
        else
        {
            for (var i = 0; i < count; i++)
                Items.RemoveAt(index);
        }

        RaiseReset();
    }

    public void ReplaceAll(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        CheckReentrancy();
        Items.Clear();
        if (Items is List<T> list)
        {
            list.AddRange(items);
        }
        else
        {
            foreach (var item in items)
                Items.Add(item);
        }

        RaiseReset();
    }

    public void ApplyBatch(Action<List<T>> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        CheckReentrancy();
        if (Items is List<T> list)
        {
            mutate(list);
        }
        else
        {
            var copy = new List<T>(Items);
            mutate(copy);
            Items.Clear();
            foreach (var item in copy)
                Items.Add(item);
        }

        RaiseReset();
    }

    private void RaiseReset()
    {
        OnPropertyChanged(CountChangedArgs);
        OnPropertyChanged(IndexerChangedArgs);
        OnCollectionChanged(ResetChangedArgs);
    }
}
