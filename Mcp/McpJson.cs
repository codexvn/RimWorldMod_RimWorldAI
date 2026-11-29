using System.Text.Encodings.Web;
using System.Text.Json;

namespace SimpleMspServer.Mcp
{
    /// <summary>
    /// 把结构化数据序列化成 JSON 文本、并且这段文本本身就是要交给客户端的内容时使用的序列化入口，目前只有 get_game_speed
    /// 属于这种情况：它把一段 JSON 文本当作文本结果返回，这段文本在协议层的外层 JSON 里是一个字符串值，其中的 \uXXXX 会
    /// 连同前面的反斜杠一起被转义成 \\uXXXX，客户端解析后看到的就是这串转义，无法再还原成中文。
    /// .NET 默认的编码器会把所有非 ASCII 字符写成 \uXXXX，一个汉字因此占 6 个字节，这里改用不转义非 ASCII 字符的编码器。
    ///
    /// 只在中间环节使用的 JSON 文本不需要这里的编码器，直接用 JsonSerializer 的默认选项：协议层自己的消息由 SDK 序列化；
    /// 交给 SendEvent 的参数会先被解析成 JsonNode，再由 SDK 序列化。
    ///
    /// 编码器名字里的 Unsafe 指它不转义 HTML 敏感字符。这些 JSON 只经本机 HTTP 传输、由 JSON 解析器消费，没有 HTML 消费方，
    /// 所以可以使用。
    /// </summary>
    public static class McpJson
    {
        private static readonly JsonSerializerOptions Options = new()
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
    }
}
