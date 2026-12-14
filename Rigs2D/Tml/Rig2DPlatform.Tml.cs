using InnoVault.Rigs2D.Runtime;
using InnoVault.Rigs2D.Solvers;
using Microsoft.Xna.Framework;
using Terraria;

namespace InnoVault.Rigs2D
{
    //游戏宿主实现：将 Rigs2D 平台桥接装配到 tModLoader 与 InnoVault
    public static partial class Rig2DPlatform
    {
        static partial void InstallHost() {
            ErrorSink = VaultMod.LoggerError;
            InfoSink = message => VaultMod.Instance?.Logger.Info(message);
            TickSource = () => Main.GameUpdateCount;
            ServerCheck = () => Main.dedServ;
            MainThreadQueue = Main.QueueMainThreadAction;
            TileLight = world => Lighting.GetColor((int)(world.X / 16f), (int)(world.Y / 16f));
            TileCollide = (position, delta) => Collision.noSlopeCollision(position - new Vector2(3f), delta, 6, 6, true, true);
            GroundProbe = Rig2DGround.TileProbe;
            DebugPixel = () => VaultAsset.placeholder2?.Value;
            DebugText = (sb, text, pos, color, scale) => Utils.DrawBorderString(sb, text, pos, color, scale);
            Stepped = Rig2DSystem.NoteStepped;
        }
    }
}
