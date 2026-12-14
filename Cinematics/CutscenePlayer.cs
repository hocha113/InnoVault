using Terraria.ModLoader;

namespace InnoVault.Cinematics
{
    internal sealed class CutscenePlayer : ModPlayer
    {
        //镜头由镜头栈在所有 ModifyScreenPosition 之后统一应用（见 CutsceneSystem）
        public override void SetControls() {
            if (VaultUtils.isServer || Player.whoAmI != Terraria.Main.myPlayer) {
                return;
            }

            CutsceneDirector.ApplyCameraInputLock(Player);
        }
    }
}
