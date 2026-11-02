namespace ACE.Server.Network.GameAction.Actions
{
    public static class GameActionTargetedMeleeAttack
    {
        [GameAction(GameActionType.TargetedMeleeAttack)]
        public static void Handle(ClientMessage message, Session session)
        {
            if (ACE.Server.Vehicles.VehicleManager.IsSeated(session.Player) || ACE.Server.Vehicles.VehicleBailout.IsFalling(session.Player)) return; // holtburger vehicles fork: no combat, spells, Use or recall while seated / falling (DESIGN §4.3)
            var targetGuid = message.Payload.ReadUInt32();
            var attackHeight = message.Payload.ReadUInt32();
            var powerLevel = message.Payload.ReadSingle();

            session.Player.HandleActionTargetedMeleeAttack(targetGuid, attackHeight, powerLevel);
        }
    }
}
