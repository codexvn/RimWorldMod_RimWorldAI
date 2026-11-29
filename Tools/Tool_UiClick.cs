using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using RimWorldMCP;
using SimpleMspServer.Mcp;

namespace RimWorldMCP.Tools
{
    /// <summary>ui_click 工具：对快照中的按钮控件武装返回值覆盖，触发帧里覆盖其点击结果。</summary>
    public class Tool_UiClick : ITool, INoMapRequired, IAvailableInMainMenu
    {
        public string Name => "ui_click";

        public string Description =>
            "点击游戏界面上的按钮（对齐 DevTools/Playwright click：不依赖鼠标与窗口焦点）。主菜单下所有按钮都可用，包括主菜单按钮这类窗口外的屏幕区域控件；" +
            "存档中只有窗口内的按钮可用，主标签栏、警报条等屏幕区域控件请用对应的语义工具。" +
            "ref 取自 ui_snapshot 输出的 [cN@M]，原样复制；ref 绑定它所在的快照，界面结构变化后即失效并报「已过期」，此时重新调用 ui_snapshot。" +
            "存档中游戏未暂停时自动暂停以保证目标稳定。返回点击结果与受影响窗口（含新打开的窗口）的最新控件状态，不含悬停说明。";

        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                @ref = new { type = "string", description = "目标按钮的控件标识，取自 ui_snapshot 输出的 [cN@M]（如 c64@7），原样复制" }
            },
            required = new[] { "ref" }
        });

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            if (args == null)
                return ToolResult.Error("缺少参数");

            var (r, refError) = UiInteraction.ParseRef(args.Value);
            if (refError != null)
                return ToolResult.Error(refError);

            var prep = await McpCommandQueue.DispatchAsync(() => UiInteraction.PrepareTargets(new List<UiRef> { r }, value: null));
            if (prep.Error != null)
                return ToolResult.Error(prep.Error);

            return await UiInteraction.ExecuteOverrideAsync(prep, "已点击按钮");
        }

        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args) => null;
    }
}
