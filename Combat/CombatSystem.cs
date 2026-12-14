using Terraria.ModLoader;

namespace InnoVault.Combat
{
    //战斗体积系统的生命周期：切换世界时清空攻击体积与受击盒，模组卸载时同时清空事件监听
    internal sealed class CombatSystem : ModSystem
    {
        public override void OnWorldUnload() {
            AttackVolumes.Clear();
            NPCHurtbox.ClearAll();
        }

        public override void ClearWorld() {
            AttackVolumes.Clear();
            NPCHurtbox.ClearAll();
        }

        public override void Unload() {
            AttackVolumes.Clear();
            HitEvents.Clear();
        }
    }
}
