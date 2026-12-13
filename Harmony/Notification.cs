namespace RimWorldMCP.Harmony
{
    public enum NotificationType
    {
        Letter,
        Message,
        AlertStart,
        AlertEnd
    }

    public class Notification
    {
        public NotificationType Type { get; set; }
        public string Label { get; set; } = string.Empty;
        public string? Text { get; set; }
        public string DangerLabel { get; set; } = string.Empty;
        public int Priority { get; set; }
        public System.Collections.Generic.List<string>? Culprits { get; set; }
        public int Tick { get; set; }
        public int Id { get; set; }    // Letter ID（仅 Letter 类型有效）
        public string? Location { get; set; }    // lookTargets 提取的地图坐标摘要
        public string? AlertKey { get; set; }    // Alert 类型名（AlertStart 或由 Alert_Critical 派生的 Message）
        public bool IsSilent { get; set; }       // 原版静默类消息（如 SilentInput），不中断推进但可展示友好前缀

        public string PriorityLabel => Priority switch
        {
            2 => "紧急",
            1 => "高",
            _ => "普通"
        };
    }
}
