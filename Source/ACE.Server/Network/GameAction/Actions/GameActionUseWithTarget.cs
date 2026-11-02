using System;

namespace ACE.Server.Network.GameAction.Actions
{
    public static class GameActionUseWithTarget
    {
        [GameAction(GameActionType.UseWithTarget)]
        public static void Handle(ClientMessage message, Session session)
        {
            if (ACE.Server.Vehicles.VehicleManager.IsSeated(session.Player) || ACE.Server.Vehicles.VehicleBailout.IsFalling(session.Player)) return; // holtburger vehicles fork: no combat, spells, Use or recall while seated / falling (DESIGN §4.3)
            uint sourceObjectGuid = message.Payload.ReadUInt32();
            uint targetObjectGuid = message.Payload.ReadUInt32();

            //Console.WriteLine($"{session.Player.Name}.UseWithTarget({sourceObjectGuid:X8}, {targetObjectGuid:X8})");

            session.Player.HandleActionUseWithTarget(sourceObjectGuid, targetObjectGuid);
        }
    }
}
