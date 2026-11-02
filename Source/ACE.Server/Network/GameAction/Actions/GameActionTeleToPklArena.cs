namespace ACE.Server.Network.GameAction.Actions
{
    /// <summary>
    /// Teleports a player killer lite to the PKLite arena
    /// </summary>
    public static class GameActionTeleToPklArena
    {
        [GameAction(GameActionType.TeleToPklArena)]
        public static void Handle(ClientMessage message, Session session)
        {
            if (ACE.Server.Vehicles.VehicleManager.IsSeated(session.Player) || ACE.Server.Vehicles.VehicleBailout.IsFalling(session.Player)) return; // holtburger vehicles fork: no combat, spells, Use or recall while seated / falling (DESIGN §4.3)
            session.Player.HandleActionTeleToPklArena();
        }
    }
}
