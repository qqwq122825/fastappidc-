namespace SingleProcessPreview;

internal static class ResultDetailTests
{
    // Called by the existing store self-test in a fresh, disposable directory.
    internal static int Run(string root)
    {
        int step = 810;
        try
        {
            var a = new StoredOutcome(1,1,2,7000) { DeviceLabel=1, DeviceUseCount=1,
                TimeoutCount=1, Unavailable503Count=1 };
            var b = new StoredOutcome(2,8,2,9000) { DeviceLabel=1, DeviceUseCount=2,
                Unavailable503Count=2, IngressFaultCount=1, Final503=true };
            var c = new StoredOutcome(3,7,3,12000) { DeviceLabel=2, DeviceUseCount=1,
                TimeoutCount=2, IngressFaultCount=1, Unavailable503Count=1 };
            var d = new StoredOutcome(4,8,0,3200) { DeviceLabel=2, DeviceUseCount=2,
                IngressFaultCount=1, FinalIngressFault=true };
            var e = new StoredOutcome(5,3,1,7300) { DeviceLabel=2, DeviceUseCount=3, IngressFaultCount=1 };
            string path;
            using (var store = new SimulationStore(root,5))
            {
                path = store.FilePath;
                if (SimulationStore.InspectDetails(path) != default) return step;
                store.Append([b,a],2);
                step = 811;
                var committed = new StoredDetailTotals(2,4,1,0,3,1,1,0,2,2);
                if (store.Committed!=2 || SimulationStore.InspectDetails(path)!=committed) return step;
                StoredOutcome[] invalid =
                [
                    d with { Category=2 },
                    d with { Final503=true, Unavailable503Count=1, Retries=1 },
                    d with { FinalIngressFault=false, Final503=true },
                    d with { TimeoutCount=1 },
                    d with { IngressFaultCount=-1 },
                    d with { IngressFaultCount=5, Retries=3 },
                    d with { DeviceUseCount=0 },
                    d with { DeviceUseCount=1001 },
                    d with { DeviceLabel=0 },
                    d with { DeviceLabel=6 },
                    d with { Category=7, FinalIngressFault=false }
                ];
                foreach (var bad in invalid)
                {
                    step = 812;
                    // "c" would succeed alone. A bad second insert must undo its counters too.
                    try { store.Append([c,bad],2); return step; } catch (IOException) { }
                    if (store.Committed!=2 || SimulationStore.InspectDetails(path)!=committed) return step;
                }
                step = 813;
                store.Append([e,c,d],3);
                store.Finish(true);
            }
            if (SimulationStore.InspectDetails(path)!=new StoredDetailTotals(5,8,3,1,4,1,4,1,5,3)) return step;
            foreach (var expected in new[]{a,b,c,d,e})
                if (SimulationStore.InspectRow(path, expected.Number)!=expected) return step;

            step = 814;
            // Cross-check SQL aggregates against an independently advanced real offline model.
            // The ten-million-row acceptance case reuses its own DB separately.
            const int size = 4001, quota = 7;
            var model = new VirtualSimulation(size,32,4300,1,9357,deviceUses:quota);
            var batch = new StoredOutcome[127];
            StoredOutcome first = default, last = default;
            using (var store = new SimulationStore(root,size))
            {
                path = store.FilePath;
                while (!model.Finished)
                {
                    int n = model.AdvanceBatch(long.MaxValue,4096,batch);
                    if (n<=0) return step;
                    if (first==default) first=batch[0];
                    last=batch[n-1];
                    store.Append(batch,n);
                }
                store.Finish(true);
            }
            step = 815;
            var sql = SimulationStore.InspectDetails(path);
            if (sql != new StoredDetailTotals(size,model.Retries,model.TimeoutEvents,model.TimedOut,
                    model.Unavailable503Events,model.Final503Rows,model.IngressFaultEvents,model.FinalIngressFaultRows,
                    size,quota) || sql.TimeoutEvents==0 || sql.Unavailable503Events==0 || sql.IngressFaultEvents==0 ||
                SimulationStore.InspectRow(path,first.Number)!=first || SimulationStore.InspectRow(path,last.Number)!=last)
                return step;
            return 0;
        }
        catch (Exception) { return step; }
    }
}
