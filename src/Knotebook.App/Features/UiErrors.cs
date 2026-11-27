using Knotebook.Application;

namespace Knotebook.App.Features;

internal static class UiErrors
{
    public static string Describe(Exception error) => error switch
    {
        LocalStateChangedException => "数据已变化，请重新打开页面后再操作。",
        OperationCanceledException => "操作已取消或请求超时。",
        HttpRequestException => "网络请求失败，请检查连接、授权与服务配置。",
        System.Text.Json.JsonException or KeyNotFoundException => "返回数据格式与预期不符。",
        ArgumentException or InvalidDataException or InvalidOperationException => error.Message,
        _ => "操作未完成，请重试。"
    };
}
