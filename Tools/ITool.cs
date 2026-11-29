using System.Text.Json;
using System.Threading.Tasks;
using Verse;

namespace RimWorldMCP.Tools
{
    public interface ITool
    {
        string Name { get; }
        string Description { get; }
        JsonElement InputSchema { get; }
        Task<ToolResult> ExecuteAsync(JsonElement? args);
        /// <summary>从大模型参数中提取目标区域 (minX,minZ,maxX,maxZ)，返回 null 表示无需移动视角</summary>
        (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args);
    }

    /// <summary>可选接口：实现此接口的工具在注册时根据 IsAvailable 决定是否注册</summary>
    public interface IHasAvailability
    {
        bool IsAvailable { get; }
    }

    /// <summary>标记接口：实现此接口的工具在没有加载地图时也能执行</summary>
    public interface INoMapRequired { }

    /// <summary>标记接口：实现此接口的工具调用后需要 advance_tick 推进才能看到结果</summary>
    public interface IRequiresAdvanceTick { }

    /// <summary>标记接口：实现此接口的工具只读取状态、不改变游戏状态。ToolRegistry 据此向客户端声明 readOnlyHint。</summary>
    public interface IReadOnlyTool { }

    /// <summary>
    /// 标记接口：实现此接口的工具，文本结果原样交给客户端，ToolRegistry 不去掉其中的富文本标记。
    /// 只应标给输出内容本身就是代码、标记文本或任意原值的工具（例如 eval）：这些结果里的尖括号和名字标签写法是数据而不是格式。
    /// </summary>
    public interface IRawTextTool { }

    /// <summary>
    /// 标记接口：实现此接口的工具在游戏停在主菜单时也能执行，它发起的主线程调度会被放行。
    /// 只应标给不依赖已加载存档的工具：主菜单下没有 Game、没有地图，标了它的工具要自己在没有存档的状态下正常工作
    /// （例如操作主菜单界面，或本身就是为了加载存档）。依赖存档的工具不要标，它们在主菜单下应当立即失败。
    /// 与 INoMapRequired 不同：后者只免除地图检查，本接口还决定主线程调度是否放行。
    /// </summary>
    public interface IAvailableInMainMenu { }

    /// <summary>
    /// i_know_danger 确认参数的统一读取与守卫。丢弃未保存进度的工具（load_game / restart_game / restart_process）
    /// 共用这一份实现，保证三个工具的安全模型一致：同一套参数名、同一种拒绝文案结构。
    /// </summary>
    internal static class DangerGuard
    {
        /// <summary>读取 i_know_danger 确认参数。</summary>
        public static bool Confirmed(JsonElement? args) =>
            args.HasValue && args.Value.TryGetProperty("i_know_danger", out var value) && value.ValueKind == JsonValueKind.True;

        /// <summary>
        /// 主线程调用：游戏在存档中且未确认时返回拒绝文案，其余情况返回 null。
        /// actionDescription 用动词短语描述将要发生的事，例如「加载另一个存档」。
        /// </summary>
        public static string? RejectIfUnconfirmedInSave(JsonElement? args, string actionDescription)
        {
            if (Current.Game == null || Confirmed(args))
                return null;
            return $"当前在存档中，{actionDescription}会丢弃未保存的进度。确认这一点请传 i_know_danger=true；"
                + "想保留进度请先保存再操作。";
        }
    }

    public class ToolResult
    {
        public string Text { get; set; } = "";
        public bool IsError { get; set; }
        public byte[]? ImageData { get; set; }
        public string? ImageMimeType { get; set; }

        public static ToolResult Success(string text) => new() { Text = text };
        public static ToolResult SuccessWithImage(string text, byte[] imageData, string imageMimeType)
            => new() { Text = text, ImageData = imageData, ImageMimeType = imageMimeType };
        public static ToolResult Error(string text) => new() { Text = text, IsError = true };
    }
}
