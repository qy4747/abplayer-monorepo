using System;

namespace ABPlayer
{
    // Keep the audience vocabulary independent of how each venue draws it.
    public enum DanmakuReaction { Speech, Cheer, Laugh, Tension, Moved, Surprise }

    public static class DanmakuKeywords
    {
        static readonly (DanmakuReaction reaction, string[] words)[] Groups =
        {
            (DanmakuReaction.Tension, new[] { "高能", "护体", "紧张", "吓", "害怕", "别去", "快跑", "恐怖" }),
            (DanmakuReaction.Laugh, new[] { "哈哈", "笑死", "绷不住", "笑喷", "233", "www", "lol" }),
            (DanmakuReaction.Moved, new[] { "泪", "哭", "呜呜", "感动", "破防", "致敬", "心疼" }),
            (DanmakuReaction.Cheer, new[] { "好帅", "太帅", "好美", "绝了", "666", "燃", "神作", "起立", "牛", "太强" }),
            (DanmakuReaction.Surprise, new[] { "卧槽", "居然", "天啊", "哇", "震撼", "？！", "！？", "!!", "！！" })
        };

        public static DanmakuReaction Classify(string text)
        {
            if (!string.IsNullOrEmpty(text))
                foreach (var group in Groups)
                    foreach (var word in group.words)
                        if (text.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0) return group.reaction;
            return DanmakuReaction.Speech;
        }
    }
}
