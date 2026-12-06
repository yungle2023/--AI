using System;
using System.Windows;
using System.Windows.Controls.Primitives;

namespace BetterGenshinImpact.View.Pages;

public sealed class BoardCardGrid : UniformGrid
{
    public double PreferredCellWidth { get; set; } = 208;
    public bool BalanceRows { get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        int count = Math.Max(1, InternalChildren.Count);
        int columns = double.IsFinite(availableSize.Width)
            ? Math.Max(1, (int)(availableSize.Width / PreferredCellWidth))
            : count;
        if (BalanceRows)
        {
            int rows = (int)Math.Ceiling((double)count / columns);
            columns = (int)Math.Ceiling((double)count / rows);
        }
        if (Columns != columns) Columns = columns;
        return base.MeasureOverride(availableSize);
    }
}