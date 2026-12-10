using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using BGOverlay.Diagnostics;
using WinApiBindings;

namespace BGOverlay
{
    public delegate void ProcessStateChangedHandler(string processName, int pid);

    public class ProcessHacker
    {
        private readonly Process launchGame;
        private bool waitingForBorderlessWindow;
        public ProcessHacker() { }
        public ProcessHacker(Process game) { launchGame = game; }

        public Process Proc;
        private IntPtr hProc;        
        private IntPtr moduleBase;

        public event ProcessStateChangedHandler ProcessDestroyed;
        public event ProcessStateChangedHandler ProcessFound;
        public event ProcessStateChangedHandler ProcessHooked;
        public event Action<int, BGEntity, int> HealthLost;

        public List<BGEntity> entityList;

        public ObservableCollection<String> TextEntries = new ObservableCollection<string>();
        public ResourceManager ResourceManager { get; private set; }
        public List<BGEntity> NearestEnemies { get; private set; }
        // A completed scan for the overhead display, including actors hidden from the radar list.
        private volatile BGEntity[] overheadActors = Array.Empty<BGEntity>();
        public IReadOnlyList<BGEntity> OverheadActors => overheadActors;
        // The selected caster can be off screen, or hidden by the radar list filters.
        private volatile BGEntity[] targetingActors = Array.Empty<BGEntity>();
        public IReadOnlyList<BGEntity> TargetingActors => targetingActors;

        private List<BGEntity> entityListTemp = new List<BGEntity>();
        private List<BGEntity> allEntities    = new List<BGEntity>();
        private static IntPtr entityListPtr   = IntPtr.Zero;
        public static string gameName = "Baldur";

        // Slot index -> already-constructed BGEntity, kept across ticks so an unchanged
        // creature only pays for a full pointer-chasing reconstruction once, and every
        // later tick just re-reads its volatile fields (position/HP/buffs-pointer targets).
        private readonly Dictionary<int, (BGEntity Template, short HP, uint Time)> entityPool =
            new Dictionary<int, (BGEntity, short, uint)>();
        private readonly HashSet<int> seenIndexes = new HashSet<int>();

        // Set from the UI thread (InvalidateEntityCache), consumed only at the top of MainLoop()
        // on its own dedicated thread - entityPool is only ever touched from there, so routing
        // the actual Clear() through this flag avoids mutating it concurrently with MainLoop()'s
        // own reads/writes of it.
        private volatile bool cacheInvalidationRequested;

        // Same rationale as cacheInvalidationRequested, scoped to a single slot: queued from
        // the UI thread (InvalidateEntity) when an EnemyControl is opened for that entity, and
        // only dequeued/applied to entityPool at the top of MainLoop() on its own thread.
        private readonly ConcurrentQueue<int> pendingEntityInvalidations = new ConcurrentQueue<int>();

        private const int SlotSize       = 16;

        // A user-mode heap address on Windows is neither in the first 64 KB (reserved, never
        // mapped) nor above the 47-bit user address limit. Slot bytes that fall outside that
        // range are not a pointer at all, whatever else they might be.
        private const long MinPlausibleAddress = 0x10000;
        private const long MaxPlausibleAddress = 0x7FFFFFFFFFFF;

        // Slot position -> the pointer that was in it when a build last found no creature there.
        // Most of the scanned range is not the entity array, and those thousands of slots used to
        // be re-discovered from scratch on every pass: built, rejected, forgotten, repeat. Keyed
        // on the pointer value rather than the slot alone so the entry invalidates itself the
        // moment the slot points somewhere new - which is also what makes an area change take
        // care of itself, with nothing here needing to know what an area is.
        private readonly Dictionary<int, long> deadSlots = new Dictionary<int, long>();

        private long tickCounter;

        // A remembered slot is still re-checked once every this many ticks, staggered by its own
        // position so a slice of them comes up on each pass rather than all at once. Nothing is
        // written off permanently on the strength of one look, and the steady-state cost is a
        // fraction of the builds it replaces.
        private const int DeadSlotRetryTicks = 8;

        private const int ScanChunkSlots = 4096; // 64KB/chunk - far fewer syscalls than one-per-slot, small enough to stay a plain gen0 allocation.

        public void MainLoop()
        {
            CycleProfiler.Instance.BeginCycle();

            // Opens this tick's read caches for the area-wide and game-wide values every entity
            // would otherwise re-read for itself. Must be on this thread - see BGEntity.BeginTick.
            BGEntity.BeginTick();

            tickCounter++;

            if (cacheInvalidationRequested)
            {
                entityPool.Clear();
                deadSlots.Clear();
                cacheInvalidationRequested = false;
            }

            while (pendingEntityInvalidations.TryDequeue(out var invalidatedIndex))
            {
                entityPool.Remove(invalidatedIndex);
            }

            TwitchRelayClient.Instance.UpdateConfig(Configuration.TwitchIntegrationEnabled, Configuration.TwitchRelayUrl, Configuration.TwitchStreamKey, Configuration.TwitchControlKey, Configuration.TwitchBroadcasterLogin);

            entityListTemp.Clear();
            allEntities.Clear();
            seenIndexes.Clear();
            if (Proc.HasExited)
            {
                if (launchGame != null) return; // The companion exits with its launching game.
                NearestEnemies?.Clear();
                TextEntries.Clear();
                entityPool.Clear();
                deadSlots.Clear();
                ProcessDestroyed?.Invoke(gameName, Proc.Id);
                this.Init();
            }
            else if (waitingForBorderlessWindow)
            {
                Proc.Refresh();
                makeBorderless(Proc.MainWindowHandle);
            }
            Configuration.UpdateTaskbarFullscreen();

            var staticEntityList26= moduleBase + 0x68D438 + 0x18; // 2.6 entity array
            IntPtr staticEntityList27 = moduleBase + (gameName == "baldur" ? 0x68F910 : 0x695910); // 2.7 entity array

            var test = WinAPIBindings.FindDMAAddy(entityListPtr, new int[] { });
            var length = 65535;
            var marginOfError = 500;

            // First i = 32016
            int entitiesBuilt  = 0;
            int entitiesReused = 0;

            int startOffset        = 2000 * 16;
            int endOffsetExclusive = length * 16 + marginOfError;
            int chunkBytes         = ScanChunkSlots * SlotSize;

            // This used to issue one ReadProcessMemory syscall per 16-byte slot (~63k
            // syscalls/tick just to check whether a slot is the 65535 "empty" sentinel).
            // Reading the same range in a handful of larger chunks and parsing the index
            // out of the local buffer reads the exact same bytes for a fraction of the
            // syscalls.
            for (int chunkStart = startOffset; chunkStart < endOffsetExclusive; chunkStart += chunkBytes)
            {
                int bytesToRead = Math.Min(chunkBytes, endOffsetExclusive - chunkStart);
                byte[] chunk;
                try
                {
                    chunk = WinAPIBindings.ReadBytes(test + chunkStart, bytesToRead);
                }
                catch (Exception ex)
                {
                    Logger.Error("Error reading actor list chunk!", ex);
                    continue;
                }
                CycleProfiler.Instance.AddSlotRead();

                for (int offset = 0; offset + 4 <= bytesToRead; offset += SlotSize)
                {
                    try
                    {
                        var index = BitConverter.ToInt32(chunk, offset);
                        if (index == 65535)
                            continue;

                        seenIndexes.Add(index);

                        var i = chunkStart + offset;

                        // The pooled template is never mutated - RefreshedCopy() hands back a
                        // brand new object each time (cheap: it only re-reads the volatile
                        // fields, the static ones are copied in memory) so entityListTemp
                        // always holds a fresh, private-to-this-tick snapshot, same as when
                        // every entity was fully reconstructed from scratch.
                        BGEntity newEntity = null;
                        if (entityPool.TryGetValue(index, out var previous))
                        {
                            newEntity = previous.Template.RefreshedCopy();
                            if (newEntity != null)
                            {
                                entitiesReused++;
                                entityPool[index] = (previous.Template, newEntity.CurrentHP, newEntity.GameTime);
                                if (previous.HP > 0 && newEntity.CurrentHP < previous.HP && newEntity.GameTime >= previous.Time)
                                    HealthLost?.Invoke(Proc.Id, newEntity, previous.HP - newEntity.CurrentHP);
                            }
                            CycleProfiler.Instance.AddRefresh();
                        }

                        if (newEntity == null)
                        {
                            var entityPtr = test + i + 0x8;

                            // The creature's address is sitting in the chunk already copied out
                            // of the game - the slot's pointer field is these eight bytes. Taking
                            // it here rather than letting BGEntity chase it saves a syscall per
                            // candidate slot, and a value that isn't even a plausible address is
                            // thrown out without touching the game at all. Between that and the
                            // dead-slot cache below, the thousands of slots in this range that
                            // are not the entity array cost nothing per pass instead of a full
                            // build each.
                            IntPtr knownBase = IntPtr.Zero;
                            long rawBase = 0;

                            if (offset + SlotSize <= bytesToRead)
                            {
                                // Unsigned on the 32-bit path: a high address would come back
                                // as a negative int and be rejected as implausible.
                                rawBase = IntPtr.Size == 8
                                    ? BitConverter.ToInt64(chunk, offset + 0x8)
                                    : BitConverter.ToUInt32(chunk, offset + 0x8);

                                if (rawBase < MinPlausibleAddress || rawBase > MaxPlausibleAddress)
                                    continue;

                                knownBase = new IntPtr(rawBase);

                                // Asked and answered: this slot pointed here last time and there
                                // was no creature at the other end. Costs nothing to check, since
                                // the pointer it compares came out of the chunk already copied.
                                long deadPointer;
                                if (deadSlots.TryGetValue(i, out deadPointer)
                                    && deadPointer == rawBase
                                    && (tickCounter + i / SlotSize) % DeadSlotRetryTicks != 0)
                                    continue;
                            }

                            entitiesBuilt++;
                            newEntity = new BGEntity(ResourceManager, entityPtr, knownBase);
                            CycleProfiler.Instance.AddBuild();

                            if (!newEntity.Loaded)
                            {
                                if (newEntity.NotACreature && rawBase != 0)
                                    deadSlots[i] = rawBase;
                                continue;
                            }

                            deadSlots.Remove(i);
                            entityPool[index] = (newEntity, newEntity.CurrentHP, newEntity.GameTime);
                        }

                        if (newEntity.Name2 == "<ERROR>" || newEntity.CurrentHP == 0)
                            continue;

                        allEntities.Add(newEntity);
                        if (Configuration.HidePartyMembers)
                        {
                            if (newEntity.EnemyAlly == 2)
                                continue;
                        }

                        if (Configuration.HideNeutrals)
                        {
                            if (newEntity.EnemyAlly == 128)
                                continue;
                        }

                        if (Configuration.HideAllies)
                        {
                            if (newEntity.EnemyAlly == 4)
                                continue;
                        }
                        newEntity.tag = index;
                        entityListTemp.Add(newEntity);
                    }
                    catch (Exception ex)
                    {
                        Logger.Error("Error during actor list scan!", ex);
                    }
                }
            }

            CycleProfiler.Instance.MarkScan();

            // Drop pooled entities whose slot didn't show up this pass (the creature died,
            // left the area, or the slot went back to the empty sentinel) so the pool tracks
            // only currently active entities instead of growing without bound.
            if (entityPool.Count > 0)
            {
                var stale = entityPool.Keys.Where(k => !seenIndexes.Contains(k)).ToList();
                foreach (var k in stale)
                    entityPool.Remove(k);
            }

            CycleProfiler.Instance.MarkPrune();

            entityList = entityListTemp;

            overheadActors = allEntities.Where(clip).ToArray();
            targetingActors = allEntities.ToArray();
            if (allEntities.Count == 0)
            {
                entityListPtr = entityListPtr == staticEntityList27 ? staticEntityList26 : staticEntityList27;
            }
            this.NearestEnemies = entityListTemp.Where(y => clip(y)).ToList();
            TextEntries         = new ObservableCollection<string>(NearestEnemies.Select(x => x.ToString()));

            CycleProfiler.Instance.MarkFilter();

            // allEntities (not entityListTemp/NearestEnemies) - those are already filtered by
            // the HidePartyMembers/HideNeutrals/HideAllies radar display options, which have
            // nothing to do with what gets sent to the relay.
            if (Configuration.TwitchIntegrationEnabled)
            {
                var partyMembers = allEntities.Where(x => x.EnemyAlly == 2).ToList();
                TwitchRelayClient.Instance.PushPartySnapshot(partyMembers);

                // First party member by slot index - conventionally the protagonist in BG. Read
                // fresh rather than via LoadDerivedStats(), which would mutate an entity the UI
                // thread may be reading at the same time.
                var leader = partyMembers.FirstOrDefault();
                if (leader != null)
                    TwitchRelayClient.Instance.ProtagonistLevel = leader.ReadClassLevel();

                GameSpawnBridge.Instance.Pump();
            }

            CycleProfiler.Instance.MarkTwitch();
            CycleProfiler.Instance.NoteEntities(seenIndexes.Count, entitiesBuilt, entitiesReused, NearestEnemies.Count);

            // RefreshTimeMS is a period, not an extra delay. Sleeping the full amount *after*
            // doing the work made every cycle (work + RefreshTimeMS) longer than the setting by
            // however long that tick happened to take, so "300" quietly meant 350 in a crowded
            // area and 310 in an empty one. Subtracting what this iteration already spent keeps
            // the rate the box asks for wherever the machine can manage it, and degrades to
            // running flat out where it can't, rather than compounding.
            //
            // One caveat this doesn't cover: MainWindow's enemy-control and list updates run
            // after this returns, still inside the same cycle, so they land on top of the period.
            // The Diagnostics tab shows the real rate next to the requested one for that reason.
            var sleepMs = Configuration.RefreshTimeMS - (int)CycleProfiler.Instance.ElapsedThisCycleMs();
            if (sleepMs > 0)
                Thread.Sleep(sleepMs);

            CycleProfiler.Instance.MarkSleep();
        }

        public void Init()
        {
            overheadActors = Array.Empty<BGEntity>();
            targetingActors = Array.Empty<BGEntity>();
            Logger.Init();
            Logger.Info("Waiting for game process ...");
            
            this.Proc = launchGame;
            while (this.Proc == null)
            {
                this.Proc = Process.GetProcessesByName("Baldur").FirstOrDefault()
                    ?? Process.GetProcessesByName("icewind").FirstOrDefault();
                if (this.Proc == null) Thread.Sleep(3000);
            }
            gameName = Proc.ProcessName.ToLowerInvariant();
            Logger.Info("Game process found!");

            ProcessFound?.Invoke(Proc.ProcessName, Proc.Id);

            Configuration.Init(Proc);
            this.TextEntries     = new ObservableCollection<string>();
            this.ResourceManager = new ResourceManager();
            ResourceManager.Init();
            makeBorderless(Proc.MainWindowHandle);
            this.hProc      = WinAPIBindings.OpenProcess(WinAPIBindings.ProcessAccessFlags.All, false, Proc.Id);
            this.moduleBase = Proc.MainModule.BaseAddress;
            this.entityList = new List<BGEntity>();
            Configuration.hProc = hProc;

            ProcessHooked?.Invoke(Proc.ProcessName, Proc.Id);
        }

        bool clip(BGEntity entity1)
        {
            var checkX = entity1.X > entity1.MousePosX1 && entity1.X < entity1.MousePosX1 + entity1.ViewportWidth;
            var checkY = entity1.Y > entity1.MousePosY1 && entity1.Y < entity1.MousePosY1 + entity1.ViewportHeight;
            return checkY & checkX;
        }
        
        public void makeBorderless(IntPtr handle)
        {
            Configuration.HWndPtr = handle;
            // The native module can start the companion before SDL creates the game window.
            waitingForBorderlessWindow = Configuration.Borderless && handle == IntPtr.Zero;
            if (Configuration.Borderless && handle != IntPtr.Zero)
                Configuration.ForceBorderless(handle);
        }

        public Process GetHookedProcess()
        {
            return Proc;
        }

        /// <summary>
        /// Requests that every pooled BGEntity template be dropped, so the next tick
        /// reconstructs each one from scratch instead of reusing the cached copy. Needed
        /// after a config change whose effect is only computed at BGEntity construction time
        /// (Configuration.DebugMode's "[CRE filename]" name suffix) - without this, an
        /// already-pooled creature would keep showing the old value until it left and
        /// re-entered the pool on its own. Safe to call from any thread - the actual Clear()
        /// happens on MainLoop()'s own thread (see cacheInvalidationRequested).
        /// </summary>
        public void InvalidateEntityCache()
        {
            cacheInvalidationRequested = true;
        }

        /// <summary>
        /// Drops the pooled template for a single slot so the next tick rebuilds that one
        /// entity from scratch via the full <see cref="BGEntity"/> constructor instead of
        /// <see cref="BGEntity.RefreshedCopy"/>'s cheap volatile-fields-only refresh - used
        /// when the player opens that entity's EnemyControl, so it shows freshly-resolved
        /// data (e.g. CreResourceFilename) rather than whatever was cached from the tick it
        /// first entered the pool. Safe to call from any thread - see pendingEntityInvalidations.
        /// </summary>
        public void InvalidateEntity(int index)
        {
            pendingEntityInvalidations.Enqueue(index);
        }
    }
}
