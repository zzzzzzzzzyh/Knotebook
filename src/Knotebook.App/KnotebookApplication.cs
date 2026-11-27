using Knotebook.App.Features;

namespace Knotebook.App;

public sealed class KnotebookApplication(TodoReferencePage todoPage) : Microsoft.Maui.Controls.Application
{
    protected override Window CreateWindow(IActivationState? activationState)
    {
        var navigation = new TabbedPage();
        navigation.Children.Add(Placeholder("知识库", "知识库与导图接入位置"));
        navigation.Children.Add(todoPage);
        navigation.Children.Add(Placeholder("设置", "AI、存储与备份配置接入位置"));
        navigation.CurrentPage = todoPage;
        return new Window(navigation) { Title = "Knotebook" };
    }

    private static ContentPage Placeholder(string title, string label) => new()
    {
        Title = title,
        Content = new VerticalStackLayout
        {
            Padding = 24,
            Children = { new Label { Text = label } }
        }
    };
}
