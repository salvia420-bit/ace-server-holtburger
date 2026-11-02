namespace ACE.Server.Network.GameAction.Actions
{
    public static class GameActionRecallAllegianceHometown
    {
        [GameAction(GameActionType.RecallAllegianceHometown)]
        public static void Handle(ClientMessage clientMessage, Session session)
        {
            if (ACE.Server.Vehicles.VehicleManager.IsSeated(session.Player) || ACE.Server.Vehicles.VehicleBailout.IsFalling(session.Player)) return; // holtburger vehicles fork: no combat, spells, Use or recall while seated / falling (DESIGN §4.3)
            session.Player.HandleActionRecallAllegianceHometown();
        }
    }
}
