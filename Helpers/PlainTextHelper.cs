using System.Text.RegularExpressions;

namespace RimWorldMCP.Helpers
{
    /// <summary>
    /// 把游戏文本交给模型之前去掉富文本标记。
    /// 只删引擎当成格式解析的标签（color、b、i、size）和信件、日志里的名字标签，其余尖括号原样保留：
    /// 游戏自带的 ColoredText.StripTags 会把任意一对尖括号连同中间的文字一起删掉，
    /// 例如「血量 &lt; 50% 且温度 &gt; 0」会被删成「血量 0」。
    /// </summary>
    public static class PlainTextHelper
    {
        private static readonly Regex TagPattern = new(
            @"(?i:</?(?:color|b|i|size)(?:=[^<>]*)?>)|\(\*[A-Z][A-Za-z]+(?:=[^\s)]+)?\)|\(/[A-Z][A-Za-z]+\)",
            RegexOptions.Compiled);

        public static string Strip(string? text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            // 绝大多数输出不带标记，先做一次廉价判断，省得每个结果都跑一遍正则
            return text.IndexOf('<') < 0 && text.IndexOf("(*") < 0 && text.IndexOf("(/") < 0
                ? text
                : TagPattern.Replace(text, "");
        }
    }
}
