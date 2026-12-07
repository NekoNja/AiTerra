namespace AiTerra;

// A single scheduling rule for the SetControls chain. Manual input and emergency stop remain explicit overrides.
public static class AutomationPriority
{
    // 采集也算:走位不让出来的话,怪一来人就被 Dodge 带离树边,甚至带进坑里(1101_051522)
    // 导航为打怪停下来时不算,走位和开火要拿回去
    public static bool NavigationActive => !Nav.Game.NavRunner.FightPaused
        && (Nav.Game.NavRunner.IsActive || OtherNavigationActive);
    internal static bool OtherNavigationActive => RecedingNav.Active
        || Harvest.IsRunning;
    public static bool SuppressCombat => AutoLighting.OwnsControls || NavigationActive;

    // 站桥起点(含踩平台降下去那一段):脚下就一格宽的平台梯,走位一挪人就掉进岩浆。这期间走位让出来,开火照常。
    // 【只管这一段】:盖房、铺桥、补洞也让走位的话,人站着挨打不躲,1103 地狱补洞时被怪打死。
    // 盖房那次掉岩浆是梯子落在房址里被清场挖掉,梯子挪出房址就好了
    // 11-07:建刷怪场/战斗平台时挂在中线的绳上也算,走位一挪人就从几十格高处掉下去
    // 11-15:帮挖直通车挂在井里的绳上也算。走位对着隔墙的怪按上/跳,把帮手在绳上拽来拽去,够不着要挖的那几行
    // 挖井的人自己挂在绳上也算(11-15 测试:恶魔眼飞过来,走位按了跳,人从绳上跳出井口落到坡底,直通车停了 3 分钟)
    // 11-17:铺肉山平台(岩浆湖上方只有一行石平台)也算。走位甩钩爪、骑坐骑往下冲躲熔岩史莱姆,把人带进了岩浆(3054 列烧死)
    public static bool HoldsFooting => Arena.Hanging || HellAssist.Hanging || RopeDown.Hanging || SkyElevator.Hanging || WofArena.IsRunning
        // 12-02 鱼 7:直通车挂在绳上等水桶(RopeDown 已停,Hanging 不算了)也让,别被走位拽下绳
        || Hellevator.HoldsRope
        // 站在肉山平台上(还没开打)也让:平台只有一行,下面就是岩浆。开打以后脚归 WofFight(它自己让走位)
        || !WofFight.On && WofArena.OnPlatform(Terraria.Main.LocalPlayer)
        // 掉下肉山平台正在钩回去
        || WofArena.Falling
        // 11-18:挂在绳上铺桥(/bridge 开铺前抓稳那段、人还挂在绳上那段)。走位一躲把人从 110 行的绳上带下去,桥铺到了 166 行
        || BridgeBuilder.OnRope
        // 11-18:残血回城后走去护士那几秒。boss(魔焰眼)追着回了家,走位一直"太近往右躲",寻路走不到护士身边,人在家被压到 23 血。
        // 护士一对话就满血,先把人送过去
        || NurseRetreat.WalkingToNurse;

    public static void YieldCombat()
    {
        Combat.Stop();
        Dodge.YieldForWork();
    }
}
