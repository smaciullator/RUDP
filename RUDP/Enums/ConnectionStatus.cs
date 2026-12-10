namespace RUDP.Enums
{
    public enum ConnectionStatus : byte
    {
        NotConnected = 0,
        RequestedCoordination = 1,
        CheckingIfPossible_REQUESTER = 2,
        CheckingIfPossible_RECEIVER = 3,
        ConnectionPossible = 4,
        Connecting = 5,
        Connected = 6,
        Disconnecting = 7
    }
}
