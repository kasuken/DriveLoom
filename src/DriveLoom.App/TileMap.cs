using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using DriveLoom.Core;

namespace DriveLoom.App;

internal sealed class TileMap : Canvas
{
    private static readonly Brush[] Palette = new[] { "#80D6B6", "#B6E9BC", "#8EC9DB", "#ACC9D1", "#8AC4B8", "#D5E4BE", "#ADDCD6" }
        .Select(hex => (Brush)new BrushConverter().ConvertFromString(hex)!).ToArray();
    private readonly Stack<StorageNode> parents = new();
    private StorageNode? current;
    internal event Action<StorageNode?, bool, string>? Changed;

    public TileMap()
    {
        ClipToBounds = true;
        SizeChanged += (_, _) => Draw();
    }

    internal void Show(StorageNode root)
    {
        parents.Clear();
        Enter(root);
    }

    internal void Up()
    {
        if (parents.TryPop(out var parent)) Enter(parent);
    }

    private void Enter(StorageNode node)
    {
        current = node;
        Draw();
        Changed?.Invoke(node, parents.Count > 0, node.Children.Any(x => x.Bytes > 0)
            ? "Choose a folder to drill down, or a file to inspect its size."
            : "No files with measurable size in this folder.");
    }

    private void Draw()
    {
        Children.Clear();
        if (current == null || ActualWidth < 2 || ActualHeight < 2) return;
        var sorted = current.Children.Where(x => x.Bytes > 0).OrderByDescending(x => x.Bytes).ToArray();
        if (sorted.Length > 20)
        {
            var tail = sorted[19..];
            sorted = [.. sorted[..19], new StorageNode($"{tail.Length:N0} more items", current.FullPath,
                tail.Sum(x => x.Bytes), true, tail)];
        }
        Split(sorted, 0, sorted.Length, new Rect(0, 0, ActualWidth, ActualHeight));
    }

    private void Split(StorageNode[] nodes, int start, int count, Rect rect)
    {
        if (count == 0) return;
        if (count == 1) { Tile(nodes[start], start, rect); return; }
        double total = 0;
        for (int i = start; i < start + count; i++) total += nodes[i].Bytes;
        int pivot = 1;
        double left = nodes[start].Bytes;
        while (pivot < count - 1 && Math.Abs(total / 2 - left - nodes[start + pivot].Bytes) < Math.Abs(total / 2 - left))
            left += nodes[start + pivot++].Bytes;
        var a = rect;
        var b = rect;
        if (rect.Width >= rect.Height) { a.Width *= left / total; b.X += a.Width; b.Width = Math.Max(0, b.Width - a.Width); }
        else { a.Height *= left / total; b.Y += a.Height; b.Height = Math.Max(0, b.Height - a.Height); }
        Split(nodes, start, pivot, a);
        Split(nodes, start + pivot, count - pivot, b);
    }

    private void Tile(StorageNode node, int index, Rect rect)
    {
        var label = $"{node.Name}  ·  {Display.Bytes(node.Bytes)}";
        var button = new Button
        {
            Width = Math.Max(0, rect.Width - 2), Height = Math.Max(0, rect.Height - 2),
            Margin = new Thickness(0), Background = Palette[index % Palette.Length], BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent, Padding = new Thickness(2), ToolTip = label, ClipToBounds = true,
        };
        if (rect.Width > 50 && rect.Height > 20)
        {
            var text = new StackPanel { MaxWidth = Math.Max(1, rect.Width - 12) };
            text.Children.Add(new TextBlock { Text = node.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center });
            if (rect.Height > 52)
                text.Children.Add(new TextBlock { Text = Display.Bytes(node.Bytes), TextAlignment = TextAlignment.Center, FontFamily = new FontFamily("Consolas"), FontSize = 12 });
            button.Content = text;
        }
        AutomationProperties.SetName(button, label + (node.IsDirectory ? ", open folder" : ", file"));
        button.Click += (_, _) =>
        {
            if (node.IsDirectory && current != null) { parents.Push(current); Enter(node); }
            else Changed?.Invoke(current, parents.Count > 0, $"{node.FullPath}  ·  {Display.Bytes(node.Bytes)}");
        };
        SetLeft(button, rect.X); SetTop(button, rect.Y);
        Children.Add(button);
    }
}
