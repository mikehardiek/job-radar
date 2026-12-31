namespace JobRadar.Screening;

/// <summary>
/// A hard per-run spend limit. A call reserves its worst-case cost before it starts and settles the actual cost after.
/// The first refused reservation stops the cap for the rest of the run, so which calls ran does not depend on timing
/// after that point. Thread-safe.
/// </summary>
public sealed class SpendCap(decimal maxUsd)
{
    private readonly Lock gate = new();
    private decimal spent;
    private decimal reserved;
    private bool stopped;

    public decimal MaxUsd { get; } = maxUsd;

    public decimal Spent
    {
        get { lock (gate) return spent; }
    }

    public decimal Reserved
    {
        get { lock (gate) return reserved; }
    }

    public bool Stopped
    {
        get { lock (gate) return stopped; }
    }

    public bool TryReserve(decimal amount)
    {
        lock (gate)
        {
            if (stopped) return false;
            if (spent + reserved + amount > MaxUsd)
            {
                stopped = true;
                return false;
            }
            reserved += amount;
            return true;
        }
    }

    public void Settle(decimal reservedAmount, decimal actual)
    {
        lock (gate)
        {
            reserved -= reservedAmount;
            spent += actual; // the true cost, even above the reservation
            if (spent >= MaxUsd) stopped = true;
        }
    }
}
