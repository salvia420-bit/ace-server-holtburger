using System;

namespace ACE.Server.Network.GameAction.Actions
{
    /// <summary>
    /// Teleports you to your house, /house recall
    /// </summary>
    public static class GameActionTeleToHouse
    {
        [GameAction(GameActionType.TeleToHouse)]
        public static void Handle(ClientMessage message, Session session)
        {
            if (ACE.Server.Vehicles.VehicleManager.IsSeated(session.Player) || ACE.Server.Vehicles.VehicleBailout.IsFalling(session.Player)) return; // holtburger vehicles fork: no combat, spells, Use or recall while seated / falling (DESIGN §4.3)
            //Console.WriteLine("Received 0x262 - TeleToHouse");

            session.Player.HandleActionTeleToHouse();
        }
    }
}
