namespace Henchman.Models;

public class TradeEntry
{
    public uint      Amount;
    public bool      Enabled;
    public uint      Id;
    public TradeMode Mode;
    public bool      UseRetainer;
#if PRIVATE
    public Dictionary<string, int> BatchQuantities = [];
#endif
}

public enum TradeMode
{
    Give,
    Keep,
    AskFor,
    AskUntil,
    PARLevel
}
