namespace VisionStudio.Engine.Runtime;

public static class DiskSpaceGate
{
    public static bool TryAdmit(long freeBytes, long minFreeBytes, out string? reason)
    {
        if (minFreeBytes <= 0)
        {
            reason = null;
            return true;
        }

        if (freeBytes > minFreeBytes)
        {
            reason = null;
            return true;
        }

        reason = $"Free disk {freeBytes} bytes is at or below the {minFreeBytes} byte reserve. New cycles and frames are refused until space is freed.";
        return false;
    }
}

public static class MemoryBudget
{
    public static bool TryAdmit(long workingSetBytes, long budgetBytes, out string? reason)
    {
        if (budgetBytes <= 0)
        {
            reason = null;
            return true;
        }

        if (workingSetBytes <= budgetBytes)
        {
            reason = null;
            return true;
        }

        reason = $"Working set {workingSetBytes} bytes exceeds the {budgetBytes} byte memory budget.";
        return false;
    }
}
