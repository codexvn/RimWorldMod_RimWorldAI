using System;
using UnityEngine;
using Verse;
using RimWorldMCP.Tools;

namespace RimWorldMCP
{
    public class RimWorldMCPMod : Mod
    {
        public static RimWorldMCPMod Instance { get; private set; } = null!;
        public McpModSettings Settings { get; private set; }
        private Vector2 _scrollPos;

        public RimWorldMCPMod(ModContentPack content) : base(content)
        {
            Instance = this;
            Settings = GetSettings<McpModSettings>();
            McpLog.MinLogLevel = Settings.LogLevel;
        }

        public override string SettingsCategory()
        {
            return "RimWorld MCP";
        }

        // ===== 辅助：绘制分级标题 =====
        private static void DrawSectionHeader(Listing_Standard listing, string title)
        {
            listing.Gap(4f);
            var rect = listing.GetRect(22f);
            Widgets.DrawBoxSolid(new Rect(rect.x, rect.y + 10f, rect.width, 1f),
                new Color(0.25f, 0.25f, 0.3f, 0.6f));
            Text.Font = GameFont.Tiny;
            GUI.color = new Color(0.45f, 0.5f, 0.6f, 1f);
            Widgets.Label(new Rect(rect.x, rect.y + 2f, rect.width, 18f), title);
            GUI.color = Color.white;
            Text.Font = GameFont.Small;
            listing.Gap(2f);
        }

        // ===== 高度估算 =====
        private float CalcContentHeight()
        {
            float h = 0f;

            // 调试
            h += 60f;
            // 工具行为
            h += 142f;
            h += 130f; // AI 等待期速度策略（三态 + 慢速倍率）
            // MCP 服务器
            h += 100f;
            // 地图渲染
            h += 150f;

            // 兜底余量，防止静态估算偏差导致末尾控件不可见
            h += 80f;

            return h;
        }

        public override void DoSettingsWindowContents(Rect inRect)
        {
            var h = CalcContentHeight();
            Rect viewRect = new Rect(0f, 0f, inRect.width - 16f, h);
            Widgets.BeginScrollView(inRect, ref _scrollPos, viewRect);
            var listing = new Listing_Standard();
            listing.Begin(viewRect);

            // ==================== 调试 ====================
            DrawSectionHeader(listing, "调试");
            listing.Label($"日志级别: {McpModSettings.LogLevelLabels[(int)Settings.LogLevel]}");
            if (listing.ButtonText("切换"))
            {
                var next = (int)Settings.LogLevel + 1;
                if (next >= McpModSettings.LogLevelLabels.Length) next = 0;
                Settings.LogLevel = (LogLevel)next;
                McpLog.MinLogLevel = Settings.LogLevel;
            }

            // ==================== 工具行为 ====================
            DrawSectionHeader(listing, "工具行为");
            var cameraTools = ToolRegistry.CameraToolNames;
            var tooltip = "AI 调用带坐标参数的工具时，自动将游戏视角平滑移动到目标位置。"
                + (cameraTools.Count > 0
                    ? $"\n\n支持自动移动的工具（{cameraTools.Count} 个）：\n" + string.Join(", ", cameraTools)
                    : "");
            listing.CheckboxLabeled("调用工具时自动移动视角", ref Settings.AutoMoveCamera, tooltip);
            listing.Label($"AI 等待期时间策略: {McpModSettings.IdlePaceModeLabels[(int)Settings.IdlePaceMode]}");
            if (listing.ButtonText("切换时间策略"))
            {
                var next = (int)Settings.IdlePaceMode + 1;
                if (next >= McpModSettings.IdlePaceModeLabels.Length) next = 0;
                Settings.IdlePaceMode = (AgentIdlePaceMode)next;
                GamePaceEnforcer.ClearIdlePauseHolds();
            }
            listing.Label($"待机慢速倍率: {Settings.IdleSlowSpeed:0.#}x（{Settings.IdleSlowSpeed * 60f:0} TPS）");
            if (listing.ButtonText("切换慢速倍率"))
            {
                var opts = McpModSettings.SlowSpeedOptions;
                var idx = Array.FindIndex(opts, v => Math.Abs(v - Settings.IdleSlowSpeed) < 0.01f);
                Settings.IdleSlowSpeed = opts[(idx + 1) % opts.Length];
            }
            listing.Label("  暂停: 非 advance_tick 冻结 | 慢速: 思考时慢速流动，遇高危事件自动暂停 | 不接管: 手动游玩");
            listing.Gap(4f);
            listing.CheckboxLabeled("AI 查询时显示观察覆盖层", ref Settings.AutoObserveOverlay,
                "AI 调用搜索/网格等查询工具时，在地图上短暂显示彩色半透明标记，指示 AI 正在关注的区域。");
            listing.CheckboxLabeled("常驻显示殖民者与敌人路线", ref Settings.ShowPawnPaths,
                "在地图上常驻绘制自由殖民者（青色=常规，黄色=征召）与可见活跃敌人（红色）的寻路路径、终点圆圈及任务目标连线；截图时同步入图。");
            listing.CheckboxLabeled("advance_tick 结算后自动截图", ref Settings.AutoScreenshotOnAdvance,
                "开启后，advance_tick 必填 pos_x/end_x/pos_y/end_y 坐标范围，推进结束会截取该闭区间并复原镜头，同时返回文本与图像（Image content）；关闭后不要求传坐标且不截图（切换后需在 MCP 客户端重新同步工具列表）。");
            listing.CheckboxLabeled("自动跟踪殖民者", ref Settings.AutoTrackColonists,
                "游戏运行时自动将视角平滑移动到殖民者聚集位置。战斗时约 0.5 秒跟随一次，和平时期约 2 秒检查一次。");

            // ==================== MCP 服务器 ====================
            DrawSectionHeader(listing, "MCP 服务器");
            listing.Label("监听地址 (localhost / 0.0.0.0 / 内网 IP)");
            Settings.McpHost = listing.TextEntry(Settings.McpHost);
            listing.Label("端口");
            var portStr = listing.TextEntry(Settings.McpPort.ToString());
            if (int.TryParse(portStr, out int port) && port > 0 && port <= 65535)
                Settings.McpPort = port;

            // ==================== 地图渲染 ====================
            DrawSectionHeader(listing, "地图渲染");
            listing.Label($"分块尺寸: {Settings.ChunkWidth} x {Settings.ChunkHeight}");
            if (listing.ButtonText("切换分块宽度"))
            {
                var sizes = new[] { 16, 24, 32, 48, 64 };
                var idx = Array.IndexOf(sizes, Settings.ChunkWidth);
                Settings.ChunkWidth = sizes[(idx + 1) % sizes.Length];
                Settings.ChunkHeight = Settings.ChunkWidth;
            }
            listing.Label($"压缩方法: {McpModSettings.CompressionMethodLabels[(int)Settings.GridCompression]}");
            if (listing.ButtonText("切换压缩方法"))
            {
                var next = (int)Settings.GridCompression + 1;
                if (next >= McpModSettings.CompressionMethodLabels.Length) next = 0;
                Settings.GridCompression = (CompressionMethod)next;
            }
            listing.Label("  RLE 和行引用可降低 Token 消耗 60-80%");
            listing.Gap(4f);
            listing.Label($"网格查询模式: {McpModSettings.GridQueryModeLabels[(int)Settings.GridQueryMode]}");
            if (listing.ButtonText("切换查询模式"))
            {
                var next = (int)Settings.GridQueryMode + 1;
                if (next >= McpModSettings.GridQueryModeLabels.Length) next = 0;
                Settings.GridQueryMode = (GridQueryMode)next;
            }
            listing.Label("  Chunk: 按分块查询（压缩输出）| 坐标: 按坐标范围查询（逐行输出）");
            listing.Gap(4f);

            listing.End();
            Widgets.EndScrollView();
        }

    }
}
