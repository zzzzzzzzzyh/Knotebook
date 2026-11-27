using Knotebook.Application;
using Knotebook.Core;
using Microsoft.Maui.Graphics;

namespace Knotebook.App.Features;

internal sealed class KnowledgeMapView : GraphicsView
{
    public event EventHandler<KnowledgeRow<Topic>>? TopicTapped;
    public event EventHandler<KnowledgeRow<KnowledgePoint>>? PointTapped;

    public KnowledgeMapView(KnowledgeCatalog catalog, float zoom)
    {
        var nodes = new List<MapNode>();
        var root = Add("知识库", 0, null);
        var seen = new HashSet<Guid>();
        var ids = catalog.Topics.Select(t => t.Item.Id).ToHashSet();
        foreach (var topic in catalog.Topics.Where(t => t.Item.ParentId is null || !ids.Contains(t.Item.ParentId.Value)))
            Topic(topic, 1, root);
        foreach (var topic in catalog.Topics)
            Topic(topic, 1, root);
        var loose = catalog.Points.Where(p => p.Item.TopicId is null || !ids.Contains(p.Item.TopicId.Value)).ToArray();
        if (loose.Length > 0)
        {
            var group = Add("未分类", 1, root);
            foreach (var point in loose)
                Add(point.Item.Title, 2, group, point);
        }
        WidthRequest = (nodes.Max(n => n.Bounds.Right) + 18) * zoom;
        HeightRequest = Math.Max(300, (nodes.Max(n => n.Bounds.Bottom) + 18) * zoom);
        Drawable = new MapDrawable(nodes, zoom);
        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, e) =>
        {
            if (e.GetPosition(this) is not Point position)
                return;
            var hit = nodes.FirstOrDefault(n => n.Bounds.Contains((float)position.X / zoom, (float)position.Y / zoom));
            if (hit?.Data is KnowledgeRow<Topic> topic)
                TopicTapped?.Invoke(this, topic);
            if (hit?.Data is KnowledgeRow<KnowledgePoint> point)
                PointTapped?.Invoke(this, point);
        };
        GestureRecognizers.Add(tap);

        MapNode Add(string title, int depth, MapNode? parent, object? data = null)
        {
            var node = new MapNode(title, new RectF(16 + Math.Min(depth, 24) * 190, 16 + nodes.Count * 48, 166, 34),
                parent, data);
            nodes.Add(node);
            return node;
        }

        void Topic(KnowledgeRow<Topic> topic, int depth, MapNode parent)
        {
            if (!seen.Add(topic.Item.Id))
                return;
            var node = Add(topic.Item.Title, depth, parent, topic);
            foreach (var child in catalog.Topics.Where(t => t.Item.ParentId == topic.Item.Id))
                Topic(child, depth + 1, node);
            foreach (var point in catalog.Points.Where(p => p.Item.TopicId == topic.Item.Id))
                Add(point.Item.Title, depth + 1, node, point);
        }
    }

    private sealed record MapNode(string Name, RectF Bounds, MapNode? Parent, object? Data);

    private sealed class MapDrawable(IReadOnlyList<MapNode> nodes, float zoom) : IDrawable
    {
        public void Draw(ICanvas canvas, RectF dirtyRect)
        {
            canvas.SaveState();
            canvas.Scale(zoom, zoom);
            canvas.StrokeColor = Color.FromArgb("#718A9E");
            canvas.StrokeSize = 1.5f;
            foreach (var node in nodes)
            {
                if (node.Parent is not { } parent)
                    continue;
                var start = parent.Bounds.Right;
                var elbow = start + 10;
                canvas.DrawLine(start, parent.Bounds.Center.Y, elbow, parent.Bounds.Center.Y);
                canvas.DrawLine(elbow, parent.Bounds.Center.Y, elbow, node.Bounds.Center.Y);
                canvas.DrawLine(elbow, node.Bounds.Center.Y, node.Bounds.Left, node.Bounds.Center.Y);
            }
            canvas.FontSize = 13;
            canvas.FontColor = Color.FromArgb("#16324B");
            foreach (var node in nodes)
            {
                canvas.FillColor = node.Data is KnowledgeRow<KnowledgePoint> ? Color.FromArgb("#F1F6FA") :
                    Color.FromArgb("#DCECF8");
                canvas.FillRoundedRectangle(node.Bounds, 8);
                canvas.DrawString(node.Name, node.Bounds.X + 8, node.Bounds.Y, node.Bounds.Width - 16,
                    node.Bounds.Height, HorizontalAlignment.Left, VerticalAlignment.Center, TextFlow.ClipBounds);
            }
            canvas.RestoreState();
        }
    }
}
