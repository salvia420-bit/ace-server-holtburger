using ACE.Server.Vehicles;

namespace ACE.Server.Network.GameEvent.Events
{
    /// <summary>
    /// Any HBV1 vehicle game event (0x0900-0x0910). Built per session (game events carry a per-session sequence)
    /// and only ever sent to sessions whose ClientCapabilities granted the matching bit (VehicleManager).
    /// </summary>
    public class GameEventVehicle : GameEventMessage
    {
        public GameEventVehicle(Session session, VehicleS2C msg)
            : base((GameEventType)msg.Opcode, GameMessageGroup.UIQueue, session, 96)
        {
            msg.Write(Writer);
        }
    }
}
