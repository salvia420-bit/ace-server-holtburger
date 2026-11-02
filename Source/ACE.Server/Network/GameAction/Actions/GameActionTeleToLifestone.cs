namespace ACE.Server.Network.GameAction.Actions
{
    public static class GameActionTeleToLifestone
    {
        [GameAction(GameActionType.TeleToLifestone)]
        public static void Handle(ClientMessage message, Session session)
        {
            if (ACE.Server.Vehicles.VehicleManager.IsSeated(session.Player) || ACE.Server.Vehicles.VehicleBailout.IsFalling(session.Player)) return; // holtburger vehicles fork: no combat, spells, Use or recall while seated / falling (DESIGN §4.3)
            session.Player.HandleActionTeleToLifestone();
        }
    }
}
