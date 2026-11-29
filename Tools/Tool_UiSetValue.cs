using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using RimWorldMCP;
using SimpleMspServer.Mcp;

namespace RimWorldMCP.Tools
{
    /// <summary>ui_set_value 工具：对快照中的设值类控件（勾选框/滑动条/文本框/滚动区域）按类型覆盖返回值。</summary>
    public class Tool_UiSetValue : ITool, INoMapRequired, IAvailableInMainMenu
    {
        public string Name => "ui_set_value";

        public string Description =>
            "设置游戏界面控件的值（对齐 DevTools fill / Playwright fill：不模拟拖拽与击键），主菜单与存档中都可用：" +
            "T=勾选框（bool，设定语义：值已符合时不触发点击，并在结果里注明未改动）、S=滑动条（数值，自动收敛进范围）、" +
            "F=文本框（字符串，一次覆盖后窗口自行维持）、V=滚动区域（数值=纵向位置，或 [x,y]，或 {x,y}）。" +
            "ref / refs 取自 ui_snapshot 输出的 [cN@M]，原样复制；refs 用于同值批量（如批量勾选）。ref 绑定它所在的快照，界面结构变化后即失效并报「已过期」，此时重新调用 ui_snapshot。" +
            "游戏未暂停时自动暂停。返回设置结果与受影响窗口（含新打开的窗口）的最新控件状态，不含悬停说明。";

        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                @ref = new { type = "string", description = "目标控件标识（[cN@M]），与 refs 二选一" },
                refs = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "批量同值设置多个控件（服务多选框场景），与 ref 二选一"
                },
                value = new { description = "按控件类型：勾选框 true/false，滑动条数值，文本框字符串，滚动位置数值（纵向）或 [x,y] 或 {x,y}" }
            },
            required = new[] { "value" }
        });

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            if (args == null)
                return ToolResult.Error("缺少参数");

            var a = args.Value;
            var (refs, refError) = UiInteraction.ParseRefs(a);
            if (refError != null)
                return ToolResult.Error(refError);

            if (!a.TryGetProperty("value", out var value))
                return ToolResult.Error("缺少必填参数: value");

            var prep = await McpCommandQueue.DispatchAsync(() => UiInteraction.PrepareTargets(refs, value));
            if (prep.Error != null)
                return ToolResult.Error(prep.Error);

            return await UiInteraction.ExecuteOverrideAsync(prep, "已设置控件的值");
        }

        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args) => null;
    }
}
