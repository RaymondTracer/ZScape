using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ZScape.Controls;

internal static class PlayerListLayoutChecks
{
    private sealed record PlayerRow(string Name, int Score, int Ping, string Status);

    public static void Run()
    {
        var list = new ResizableListView
        {
            RowHeight = 22,
            FillLastVisibleColumn = false
        };
        list.AddColumn(new ListViewColumn
        {
            Key = "name", Header = "Name", Width = 220, IsStar = true, MinWidth = 10,
            CanUserHide = false, BindingPath = nameof(PlayerRow.Name)
        });
        list.AddColumn(new ListViewColumn
        {
            Key = "score", Header = "Score", Width = 55, MinWidth = 10,
            CanUserHide = false, BindingPath = nameof(PlayerRow.Score)
        });
        list.AddColumn(new ListViewColumn
        {
            Key = "ping", Header = "Ping", Width = 50, MinWidth = 10,
            CanUserHide = false, BindingPath = nameof(PlayerRow.Ping)
        });
        list.AddColumn(new ListViewColumn
        {
            Key = "status", Header = "Status", Width = 85, MinWidth = 10,
            CanUserHide = false, BindingPath = nameof(PlayerRow.Status)
        });
        list.Build(ListViewOverflowMode.AutoScroll);

        var rows = new ObservableCollection<PlayerRow>();
        list.ItemsSource = rows;
        list.UpdateRows(rows, Enumerable.Range(0, 12)
            .Select(index => new PlayerRow($"Player {index + 1}", index * 100, 50, "Playing"))
            .ToArray(), player => player.Name);

        var window = new Window { Content = list, Width = 390, Height = 145 };
        try
        {
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var hasVisibleVerticalBar = list.GetVisualDescendants().OfType<ScrollBar>()
                .Any(scrollBar => scrollBar.Orientation == Avalonia.Layout.Orientation.Vertical
                    && scrollBar.IsVisible);
            var horizontalViewer = list.GetVisualDescendants().OfType<ScrollViewer>()
                .Single(scrollViewer => scrollViewer.HorizontalScrollBarVisibility == ScrollBarVisibility.Auto);

            Check(hasVisibleVerticalBar, "Player list shows vertical scrolling when rows exceed its height");
            Check(list.GetColumnWidth(0) < 220,
                "The flexible player-name column yields width to the remaining columns");
            Check(horizontalViewer.Extent.Width <= horizontalViewer.Viewport.Width + 0.5,
                "A visible vertical scrollbar does not force horizontal overflow in the player list");
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }
}
