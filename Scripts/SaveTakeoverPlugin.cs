using Godot;
using HarmonyLib;

namespace Sts2SaveTakeover;

// 这是挂载到 Godot Autoload 的模组入口点
public partial class SaveTakeoverPlugin : Node
{
    private static Harmony _harmony;

    public override void _Ready()
    {
        // 初始化 Harmony 并应用当前程序集中的所有补丁
        _harmony = new Harmony("com.sts2.savetakeover");
        _harmony.PatchAll(System.Reflection.Assembly.GetExecutingAssembly());
        
        GD.Print("[SaveTakeover] 初始化成功！任意多人存档强行接管功能已激活。");
    }
}