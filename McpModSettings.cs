using Verse;

namespace RimWorldMCP
{
    public enum CompressionMethod { Uncompressed, RLE, RowRefRLE }
    public enum GridQueryMode { Chunk, Pos }
    public enum AgentIdlePaceMode { Off = 0, Pause = 1, HalfSpeed = 2 }

    public class McpModSettings : ModSettings
    {
        // 调试
        public LogLevel LogLevel = LogLevel.Info;

        // MCP 服务器
        public string McpHost = "0.0.0.0";
        public int McpPort = 9877;

        // 工具行为
        public bool AutoMoveCamera = true;
        public bool AutoTrackColonists = true;
        public bool AutoObserveOverlay = true;
        public bool ShowPawnPaths = true;
        public bool AutoScreenshotOnAdvance = true;

        // AI 等待期的时间策略：不接管 / 暂停 / 慢速（遇高危事件仍暂停）
        public AgentIdlePaceMode IdlePaceMode = AgentIdlePaceMode.Pause;
        public float IdleSlowSpeed = 0.2f;

        // 地图分块与压缩
        public int ChunkWidth = 32;
        public int ChunkHeight = 32;
        public CompressionMethod GridCompression = CompressionMethod.RLE;
        public GridQueryMode GridQueryMode = GridQueryMode.Chunk;

        public static readonly string[] LogLevelLabels = { "Debug", "Info", "Warn", "Error" };
        public static readonly string[] IdlePaceModeLabels = { "不接管（手动游玩）", "暂停（冻结游戏）", "慢速（遇高危暂停）" };
        public static readonly float[] SlowSpeedOptions = { 0.1f, 0.2f, 0.5f };
        public static readonly string[] CompressionMethodLabels = { "未压缩", "RLE", "行引用+RLE" };
        public static readonly string[] GridQueryModeLabels = { "Chunk", "坐标" };

        public override void ExposeData()
        {
            base.ExposeData();
            var logLevelInt = (int)LogLevel;
            Scribe_Values.Look(ref McpHost, "mcpHost", "0.0.0.0");
            Scribe_Values.Look(ref McpPort, "mcpPort", 9877);
            Scribe_Values.Look(ref logLevelInt, "logLevel", (int)LogLevel.Info);
            LogLevel = (LogLevel)logLevelInt;
            Scribe_Values.Look(ref AutoMoveCamera, "autoMoveCamera", true);
            Scribe_Values.Look(ref AutoTrackColonists, "autoTrackColonists", true);
            Scribe_Values.Look(ref AutoObserveOverlay, "autoObserveOverlay", true);
            Scribe_Values.Look(ref ShowPawnPaths, "showPawnPaths", true);
            Scribe_Values.Look(ref AutoScreenshotOnAdvance, "autoScreenshotOnAdvance", true);
            var idlePaceModeInt = Scribe.mode == LoadSaveMode.LoadingVars ? -1 : (int)IdlePaceMode;
            Scribe_Values.Look(ref idlePaceModeInt, "agentIdlePaceMode", -1);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                if (idlePaceModeInt >= 0 && idlePaceModeInt < IdlePaceModeLabels.Length)
                {
                    IdlePaceMode = (AgentIdlePaceMode)idlePaceModeInt;
                }
                else
                {
                    // 兼容旧配置中的 bool 项 agentFreezeGame
                    bool legacyFreeze = true;
                    Scribe_Values.Look(ref legacyFreeze, "agentFreezeGame", true);
                    IdlePaceMode = legacyFreeze ? AgentIdlePaceMode.Pause : AgentIdlePaceMode.Off;
                }
            }
            Scribe_Values.Look(ref IdleSlowSpeed, "agentIdleSlowSpeed", 0.2f);
            if (IdleSlowSpeed <= 0f || IdleSlowSpeed >= 1f)
                IdleSlowSpeed = 0.2f;
            var gridCompression = (int)GridCompression;
            Scribe_Values.Look(ref ChunkWidth, "chunkWidth", 32);
            Scribe_Values.Look(ref ChunkHeight, "chunkHeight", 32);
            Scribe_Values.Look(ref gridCompression, "gridCompression", (int)CompressionMethod.RLE);
            GridCompression = (CompressionMethod)gridCompression;
            var gridQueryMode = (int)GridQueryMode;
            Scribe_Values.Look(ref gridQueryMode, "gridQueryMode", (int)GridQueryMode.Chunk);
            GridQueryMode = (GridQueryMode)gridQueryMode;
        }
    }
}
