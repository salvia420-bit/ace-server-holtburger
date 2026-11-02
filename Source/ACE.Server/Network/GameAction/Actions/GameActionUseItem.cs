using System;

namespace ACE.Server.Network.GameAction.Actions
{
    public static class GameActionUseItem
    {
        [GameAction(GameActionType.Use)]
        public static void Handle(ClientMessage message, Session session)
        {
            if (ACE.Server.Vehicles.VehicleManager.IsSeated(session.Player) || ACE.Server.Vehicles.VehicleBailout.IsFalling(session.Player)) return; // holtburger vehicles fork: no combat, spells, Use or recall while seated / falling (DESIGN §4.3)
            uint itemGuid = message.Payload.ReadUInt32();

            //Console.WriteLine($"{session.Player.Name}.GameAction 0x36 - Use({itemGuid:X8})");

            session.Player.HandleActionUseItem(itemGuid);
        }
    }
}
