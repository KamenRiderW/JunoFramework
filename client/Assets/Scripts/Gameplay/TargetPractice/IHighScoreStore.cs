namespace JunoFramework.Gameplay.TargetPractice
{
    /// <summary>
    /// 打靶最高分的存储（3a-3b）：样例数据，不进框架服务；3b-5 可以换成文件、内存或别的实现。
    /// 只存一个整数：这一局结束时比它高才写。读不出来用 0，不挡开局（3a plan §4 第 7 条）。
    /// 默认实现是 PlayerPrefsHighScoreStore；测试或别的实现可以直接换掉（TargetPracticeEntry.HighScoreStore）。
    /// </summary>
    public interface IHighScoreStore
    {
        /// <summary>读最高分：没存过、损坏（不是整数，含超出 int 范围）、负数、版本不认识时返回 0；能解析且超过最大值时截到最大值。</summary>
        int Load();

        /// <summary>
        /// 写最高分（调用方保证比当前最高分高；实现自己再 clamp 到 0..最大值），返回实际存下的值（clamp 之后）。
        /// 调用方用返回值更新显示；抛异常表示没写成，调用方保持原来的最高分。
        /// </summary>
        int Save(int score);
    }
}
