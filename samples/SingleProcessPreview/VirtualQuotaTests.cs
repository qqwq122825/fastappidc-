namespace SingleProcessPreview;

// All timings and quotas belong to a synthetic integer model. No I/O is needed.
internal static class VirtualQuotaTests
{
    internal static int Run()
    {
        int step = 580;
        try
        {
            foreach (var (h, d) in new[] { (0, 1), (1001, 1), (1, 0), (1, 1001) })
            {
                try { _ = new VirtualSimulation(1, 1, 1000, 0, 53, h, d); return step; }
                catch (ArgumentOutOfRangeException) { }
            }
            step = 581;
            var one = new VirtualSimulation(1, 1, 1000, 3, 73, 1, 1);
            int lastCompleted = 0;
            while (!one.Finished)
            {
                if (one.DevicesRetired != lastCompleted || one.Completed != 0) return step;
                one.Advance(long.MaxValue, 1);
                if (one.HeaderAttempts != one.HeadersAcquired || one.HeadersRetired != one.HeaderAttempts ||
                    one.HeadersRenewed != Math.Max(0, one.HeadersAcquired - 1)) return step;
                lastCompleted = one.Completed;
            }
            if (one.TimeoutEvents != 4 || one.Retries != 3 || one.HeaderAttempts != 4 ||
                one.DevicesRetired != 1 || one.GeneratedLabels != 0 || one.Recent()[0].TimeoutCount != 4) return step;

            // Eight terminal rows per label, but five attempts per virtual coupon.
            step = 582;
            var rows = new VirtualSimulation(17, 1, 1000, 3, 83, 5, 8);
            rows.Advance(long.MaxValue, 1000);
            if (rows.TimedOut != 17 || rows.HeaderAttempts != 68 || rows.HeadersAcquired != 14 ||
                rows.HeadersRenewed != 13 || rows.HeadersRetired != 13 || rows.DevicesRetired != 2 ||
                rows.GeneratedLabels != 2 || rows.Recent()[0].DeviceLabel != 3) return step;

            step = 583;
            var defaults = new VirtualSimulation(30, 1, 1000, 0, 68);
            if (defaults.HeaderUses != 5 || defaults.DeviceUses != 29) return step;
            defaults.Advance(long.MaxValue, 1000);
            if (defaults.Completed != 30 || defaults.HeadersAcquired != 6 || defaults.HeadersRetired != 6 ||
                defaults.HeadersRenewed != 5 || defaults.DevicesRetired != 1 ||
                defaults.Recent()[0].DeviceLabel != 2 || defaults.Recent()[1].DeviceLabel != 1) return step;

            // Three slots get their first coupons independently. No renewal at the end
            // merely because their quotas are exhausted, and Stop cannot mint any more.
            step = 584;
            var parallel = new VirtualSimulation(3, 3, 1000, 1, 79, 2, 1000);
            parallel.Advance(long.MaxValue, 1000);
            if (parallel.HeaderAttempts != 6 || parallel.HeadersAcquired != 3 || parallel.HeadersRetired != 3 ||
                parallel.HeadersRenewed != 0 || parallel.DevicesRetired != 0 || parallel.TimedOut != 3) return step;
            var cancelled = new VirtualSimulation(3, 1, 1000, 3, 2, 1, 1000);
            cancelled.Advance(long.MaxValue, 2);
            if (cancelled.HeaderAttempts != 1 || cancelled.Completed != 0) return step;
            cancelled.Stop();
            cancelled.Advance(long.MaxValue, 10000);
            if (!cancelled.Stopped || cancelled.HeadersAcquired != 1 ||
                cancelled.HeadersRenewed != 0 || cancelled.DevicesRetired != 0) return step;
            step = 585;
            // Only true virtual timeouts increment this per-number counter. The
            // 5% synthetic transient failure also retries but must not appear here.
            var mixed = new VirtualSimulation(90, 8, 4000, 3, 141);
            mixed.Advance(long.MaxValue, 5000);
            var all = mixed.Recent();
            if (!mixed.Finished || all.Sum(row => row.TimeoutCount) != mixed.TimeoutEvents ||
                all.Any(row => row.TimeoutCount < 0 || row.TimeoutCount > row.Retries + 1)) return step;
            var slowOnly = new VirtualSimulation(90, 8, 6000, 3, 142);
            slowOnly.Advance(long.MaxValue, 5000);
            if (!slowOnly.Finished || slowOnly.TimeoutEvents != 0 || slowOnly.Recent().Any(row => row.TimeoutCount != 0)) return step;
            return 0;
        }
        catch (Exception) { return step; }
    }
}
