using System;

namespace ABPlayer
{
    // Keep the audience vocabulary independent of how each venue draws it.
    public enum DanmakuReaction { Speech, Cheer, Laugh, Tension, Moved, Surprise }

    public static class DanmakuKeywords
    {
        static readonly (DanmakuReaction reaction, string[] words)[] Groups =
        {
            (DanmakuReaction.Tension, new[] { "前方高能", "高能预警", "护体", "紧张", "吓", "害怕", "别去", "快跑", "恐怖", "压迫感", "细思极恐" }),
            (DanmakuReaction.Laugh, new[] { "哈哈", "笑死", "绷不住", "笑喷", "233", "www", "lol", "笑不活", "蚌埠住" }),
            (DanmakuReaction.Moved, new[] { "泪", "哭", "呜呜", "感动", "破防", "致敬", "心疼", "意难平", "爷青回", "回忆杀" }),
            (DanmakuReaction.Cheer, new[] { "好帅", "太帅", "好美", "绝了", "666", "燃", "神作", "起立", "牛", "太强",
                "好听", "开口跪", "天籁", "唱功", "合唱", "封神", "炸裂", "帅炸", "排面", "yyds", "👏", "🔥" }),
            (DanmakuReaction.Surprise, new[] { "卧槽", "居然", "天啊", "哇", "震撼", "？！", "！？", "!!", "！！", "啊啊", "名场面", "起飞", "高能" })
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
