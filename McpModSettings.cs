using Verse;

namespace RimWorldMCP
{
    public enum CompressionMethod { Uncompressed, RLE, RowRefRLE }
    public enum GridQueryMode { Chunk, Pos }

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

        // AI 管理模式：默认冻结游戏，仅 advance_tick 推进
        public bool AgentFreezeGame = true;

        // 地图分块与压缩
        public int ChunkWidth = 32;
        public int ChunkHeight = 32;
        public CompressionMethod GridCompression = CompressionMethod.RLE;
        public GridQueryMode GridQueryMode = GridQueryMode.Chunk;

        public static readonly string[] LogLevelLabels = { "Debug", "Info", "Warn", "Error" };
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
            Scribe_Values.Look(ref AgentFreezeGame, "agentFreezeGame", true);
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
