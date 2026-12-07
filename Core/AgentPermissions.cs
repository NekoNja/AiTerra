namespace AiTerra;

// 自动战斗里"能不能躲""能不能打"两个闸。个别动作(爬绳上空岛那段)会临时拉下 Dodge,
// 收尾或换世界时统一 Reset 回全开
public static class AgentPermissions
{
    public static bool Attack = true;
    public static bool Dodge = true;

    public static void Reset()
    {
        Attack = true;
        Dodge = true;
    }
}
