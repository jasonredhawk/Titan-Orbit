using TitanOrbit.ECS;
using TitanOrbit.Game;
using UnityEngine;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Puts the auto-purchase chip on one upgrade-tree card and sends the path
    /// when it changes. The price chip still buys. This chip chooses the ladder
    /// the local ship's autopilot should buy. Other AI ships do not read it.
    /// </summary>
    public static class AiUpgradeRoutePins
    {
        /// <summary>
        /// Level 1 has no chip. Levels 2–7 toggle that card. A high card turned on
        /// while every level under it is empty fills those levels at random.
        /// <paramref name="shipLevel"/> and <paramref name="shipBranch"/> are the
        /// hull this player is flying, so that fill stays on a path the ship can buy.
        /// <paramref name="storePlanetId"/> is the moon whose tree is open.
        /// </summary>
        public static void Bind(ShipUpgradeTreeNodeUI view, int shipLevel, int shipBranch, int storePlanetId)
        {
            if (view == null)
                return;
            AiUpgradeRouteState.SyncMatch();
            if (view.Level < 2)
            {
                view.SetAutoPurchasePin(false, false, null);
                return;
            }

            int level = view.Level;
            int branch = view.BranchIndex;
            bool on = AiUpgradeRouteState.IsMarked(level, branch);
            // The hull portrait already painted on this card. On the ladder it
            // replaces the old "AI" letters so the chip shows which ship was chosen.
            Sprite hull = null;
            if (on && view.PreviewImage != null)
                hull = view.PreviewImage.sprite;
            view.SetAutoPurchasePin(true, on, hull, () =>
            {
                AiUpgradeRouteState.Select(level, branch, shipLevel, shipBranch, storePlanetId);
                AiUpgradeRouteRpcClient.TrySend();
                RefreshTree(view, shipLevel, shipBranch, storePlanetId);
            });
        }

        /// <summary>
        /// Repaints every chip. Turning on a high card can light the empty levels
        /// under it, or replace a lower path that can no longer reach it. Turning
        /// a card off clears that chip, so more than the tapped card can change.
        /// </summary>
        static void RefreshTree(ShipUpgradeTreeNodeUI view, int shipLevel, int shipBranch, int storePlanetId)
        {
            ShipUpgradeTreeUI tree = view.GetComponentInParent<ShipUpgradeTreeUI>();
            if (tree == null)
            {
                Bind(view, shipLevel, shipBranch, storePlanetId);
                return;
            }

            var nodes = tree.Nodes;
            for (int i = 0; i < nodes.Count; i++)
                Bind(nodes[i], shipLevel, shipBranch, storePlanetId);
        }
    }
}
