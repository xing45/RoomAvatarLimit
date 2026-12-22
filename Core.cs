using System;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using MelonLoader;
using UnityEngine;

[assembly: MelonInfo(typeof(RoomAvatarLimit.Core), "RoomAvatarLimit", "1.1.2", "XingMang")]
[assembly: MelonGame(null, null)]

namespace RoomAvatarLimit
{
    /// <summary>
    /// Raises the room "sub avatar" placement cap (the "N/M" shown by the drag-and-drop window,
    /// and the count the game validates incoming placements against).
    ///
    /// Facts (verified against dump_20261222 / GameAssembly disassembly):
    ///   * `RoomAvatarPlacementLimit` holds `readonly int &lt;MaxSubAvatarCount&gt;k__BackingField`
    ///     at offset 0x10; `get_MaxRoomAvatarCount` returns `MaxSubAvatarCount + 1`;
    ///     `get_MaxSubAvatarCount` is folded onto a shared thunk => must NOT be patched.
    ///   * `PlacedSubAvatarSynchronizer` holds its own `_placementLimit` at offset 0x40.
    ///     If Zenject injected a different `RoomAvatarPlacementLimit` instance there than the
    ///     ones reachable from the UI holders, the synchronizer would keep enforcing 1:
    ///       - receiver `TryGetValidSnapshot` rejects any full snapshot with > 1 items
    ///         (drops it wholesale),
    ///       - the lobby owner's `ReceiveRequest` (Request / Upsert from the room creator)
    ///         drops every NEW item once `count >= MaxSubAvatarCount`.
    ///     So v1.1.2 patches the synchronizer's own `_placementLimit` instance as well
    ///     (prefixes on the synchronizer's receive/edit methods, before any limit check runs).
    ///
    /// v1.1.2 - make already-placed sub avatars visible to everyone (incl. unmodded players):
    ///   * receiver side: per-item `Sync` Upserts are NOT count-checked, only the full snapshot is;
    ///   * sender side: on a snapshot request, each placed sub avatar is pushed as its own
    ///     one-item Upsert. When the local player is the lobby owner (or creator) the private
    ///     `Broadcast(Upsert, [item])` is called directly with a bumped `_revision` (no self
    ///     `Receive` round-trip and no ReceiveRequest count / snapshot / edit checks); otherwise
    ///     the old `SendRequest(Upsert, item)` (routes the request to the lobby owner) is used.
    ///   * the burst is sent twice (1.0 s apart) and re-armed on every new join.
    /// </summary>
    public class Core : MelonMod
    {
        // (short type name, offset of its IRoomAvatarPlacementLimit field)
        private static readonly string[] HolderTypes =
        {
            "RoomAddAvatarSlotWindowObjectView",   // MonoBehaviour, field @0x98
            "RoomAddAvatarSlotObjectInstaller",    // MonoInstaller, field @0x148
        };
        private static readonly int[] HolderOffsets = { 0x98, 0x148 };

        private const int MaxSubFieldOffset = 0x10;   // <MaxSubAvatarCount>k__BackingField
        private const float Interval = 0.25f;

        private static int _target = 50;
        private static bool _verbose;
        private static float _next;
        private static HarmonyLib.Harmony _harmony;
        private static bool _patched;
        private static int _tries;
        private static readonly System.Collections.Generic.Dictionary<string, Type> _types =
            new System.Collections.Generic.Dictionary<string, Type>();
        private static readonly System.Collections.Generic.HashSet<long> _logged =
            new System.Collections.Generic.HashSet<long>();

        // ---------------- per-item re-push (new joiner sees everything) ----------------
        private const int SyncLimitFieldOffset = 0x40;     // PlacedSubAvatarSynchronizer._placementLimit
        private const int SyncRevisionFieldOffset = 0x68;  // PlacedSubAvatarSynchronizer._revision

        private static readonly string[] SyncTriggers = { "ReceiveRequest", "SendSnapshotTo", "SendRecoverySnapshotTo" };
        // prefixes that run BEFORE any placement-limit check inside the synchronizer
        private static readonly string[] SyncLimitFixers =
        {
            "Receive", "ReceiveRequest", "ReceiveSync", "TryGetValidSnapshot",
            "NotifyChanged", "NotifyDeleted", "RequestSnapshot",
            "SendSnapshotTo", "SendRecoverySnapshotTo", "RefreshAuthority",
            "ApplySnapshot", "ApplyUpsert", "CanEditSubAvatar", "get_CanEdit",
        };
        private static bool _syncPatched;
        private static int _syncTries;
        private static MethodInfo _miGetAllItems;
        private static MethodInfo _miSendRequest;
        private static MethodInfo _miIsOwner;
        private static MethodInfo _miIsCreator;
        private static MethodInfo _miBroadcast;
        private static Type _opType;
        private static Type _itemListType;
        private static MethodInfo _listAdd;
        private static object _sync;          // PlacedSubAvatarSynchronizer instance (owner side)
        private static IntPtr _syncPtr;
        private static object _items;         // List<PlacedSubAvatarSyncItem> being pushed
        private static PropertyInfo _listCountProp;
        private static MethodInfo _listCountMethod;
        private static MethodInfo _listGetItem;
        private static int _itemIndex;
        private static int _itemCount;
        private static float _nextItem;
        private static float _nextArm;
        private static int _pass;
        private static bool _modeDecided;
        private static bool _useDirect;
        private static int _sentCount;
        private static int _failCount;
        private const float ItemInterval = 0.1f;   // gap between the per-item sends
        private const float StartDelay = 0.35f;    // wait after the snapshot went out
        private const float SecondPassDelay = 1.0f;
        private const float RearmDelay = 1.0f;     // ignore duplicate trigger storms

        public override void OnInitializeMelon()
        {
            try
            {
                var cat = MelonPreferences.CreateCategory("RoomAvatarLimit", "RoomAvatarLimit");
                var e = cat.CreateEntry("MaxSubAvatars", 50, "Max sub-avatars placeable in a room");
                _target = e.Value;
                _verbose = cat.CreateEntry("VerboseLog", false, "Print RoomAvatarLimit diagnostic logs").Value;
            }
            catch (Exception ex) { MelonLogger.Warning("[RoomAvatarLimit] prefs: " + ex.Message); }

            try { _harmony = new HarmonyLib.Harmony("com.xingmang.roomavatarlimit"); } catch { }
            MelonLogger.Msg("[RoomAvatarLimit] v1.1.2 loaded (max sub avatars = " + _target + ")");
        }

        public override void OnUpdate()
        {
            try
            {
                if (!_patched) TryPatch();
                if (!_syncPatched) SyncPatch();
                PumpPush();
                if (Time.unscaledTime < _next) return;
                _next = Time.unscaledTime + Interval;
                Apply();
            }
            catch (Exception ex) { MelonLogger.Warning("[RoomAvatarLimit] update: " + ex.Message); }
        }

        // ---------------------------------------------------------------- cap

        private static void TryPatch()
        {
            if (_patched || _harmony == null || _tries++ > 1200) return;
            try
            {
                Type t = FindType("RoomAvatarPlacementLimit");
                if (t == null) return;
                MethodInfo m = t.GetMethod("get_MaxRoomAvatarCount",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (m == null) return;
                MethodInfo post = typeof(Core).GetMethod(nameof(MaxRoomPostfix),
                    BindingFlags.Static | BindingFlags.NonPublic);
                _harmony.Patch(m, postfix: new HarmonyMethod(post));
                _patched = true;
                if (_verbose) MelonLogger.Msg("[RoomAvatarLimit] patched get_MaxRoomAvatarCount (safety net -> " + (_target + 1) + ")");
            }
            catch { }
        }

        private static void MaxRoomPostfix(ref int __result)
        {
            __result = _target + 1;
        }

        private static void Apply()
        {
            for (int h = 0; h < HolderTypes.Length; h++)
            {
                Type t = FindType(HolderTypes[h]);
                if (t == null) continue;

                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(t));
                if (arr == null) continue;

                for (int i = 0; i < arr.Length; i++)
                {
                    UnityEngine.Object o;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;   // Unity fake-null semantics (destroyed component)

                    IntPtr vp;
                    try { vp = ((Il2CppObjectBase)o).Pointer; } catch { continue; }
                    if (vp == IntPtr.Zero) continue;

                    IntPtr lp;
                    try { lp = Marshal.ReadIntPtr(vp, HolderOffsets[h]); } catch { continue; }
                    if (lp == IntPtr.Zero) continue;   // not injected yet

                    int cur;
                    try { cur = Marshal.ReadInt32(lp, MaxSubFieldOffset); } catch { continue; }
                    if (cur == _target) continue;

                    try { Marshal.WriteInt32(lp, MaxSubFieldOffset, _target); } catch { }
                    if (_logged.Add(lp.ToInt64()) && _verbose)
                        MelonLogger.Msg("[RoomAvatarLimit] " + HolderTypes[h] + ": MaxSubAvatarCount " + cur + " -> " + _target);
                }
            }
        }

        // ---------------------------------------------------------------- synchronizer limit + per-item re-push

        private static void SyncPatch()
        {
            if (_syncPatched || _harmony == null || _syncTries++ > 1200) return;
            Type t = FindType("PlacedSubAvatarSynchronizer");
            if (t == null) return;

            _miGetAllItems = FindMethod(t, "GetAllItems");
            _miSendRequest = FindMethod(t, "SendRequest");
            _miIsOwner = FindMethodNoArg(t, "IsCurrentLobbyOwner");
            _miIsCreator = FindMethodNoArg(t, "IsRoomCreator");
            _miBroadcast = FindMethod(t, "Broadcast");
            if (_miGetAllItems == null || _miSendRequest == null) return;

            ParameterInfo[] ps = _miSendRequest.GetParameters();
            if (ps.Length == 2) _opType = ps[0].ParameterType;

            if (_miBroadcast != null)
            {
                ParameterInfo[] bp = _miBroadcast.GetParameters();
                if (bp.Length == 2)
                {
                    _itemListType = bp[1].ParameterType;
                    if (_itemListType != null && _itemListType.IsGenericType)
                    {
                        Type itemType = _itemListType.GetGenericArguments()[0];
                        foreach (MethodInfo am in _itemListType.GetMethods(
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                        {
                            ParameterInfo[] ap = am.GetParameters();
                            if (am.Name == "Add" && ap.Length == 1 && ap[0].ParameterType == itemType)
                            { _listAdd = am; break; }
                        }
                    }
                }
            }

            MethodInfo prefix = typeof(Core).GetMethod(nameof(SyncLimitPrefix),
                BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo post = typeof(Core).GetMethod(nameof(SyncTriggerPostfix),
                BindingFlags.Static | BindingFlags.NonPublic);

            int limitPatched = 0;
            for (int i = 0; i < SyncLimitFixers.Length; i++)
            {
                MethodInfo m = FindMethod(t, SyncLimitFixers[i]);
                if (m == null) continue;
                try { _harmony.Patch(m, prefix: new HarmonyMethod(prefix)); limitPatched++; } catch { }
            }

            int patched = 0;
            for (int i = 0; i < SyncTriggers.Length; i++)
            {
                MethodInfo m = FindMethod(t, SyncTriggers[i]);
                if (m == null) continue;
                try
                {
                    _harmony.Patch(m, postfix: new HarmonyMethod(post));
                    patched++;
                }
                catch { }
            }
            if (patched > 0)
            {
                _syncPatched = true;
                MelonLogger.Msg("[RoomAvatarLimit] patched " + patched + " sub-avatar sync trigger(s) for per-item re-push" +
                    " (limit fixers: " + limitPatched + ", direct=" + (_miBroadcast != null && _listAdd != null) + ")");
            }
        }

        // Runs BEFORE the synchronizer's own limit checks: raise the synchronizer's _placementLimit.
        private static void SyncLimitPrefix(object __instance)
        {
            try { PatchSyncLimit(__instance); } catch { }
        }

        private static void PatchSyncLimit(object sync)
        {
            if (sync == null) return;
            IntPtr sp;
            try { sp = ((Il2CppObjectBase)sync).Pointer; } catch { return; }
            if (sp == IntPtr.Zero) return;
            IntPtr lp;
            try { lp = Marshal.ReadIntPtr(sp, SyncLimitFieldOffset); } catch { return; }
            if (lp == IntPtr.Zero) return;
            int cur;
            try { cur = Marshal.ReadInt32(lp, MaxSubFieldOffset); } catch { return; }
            if (cur == _target) return;
            try { Marshal.WriteInt32(lp, MaxSubFieldOffset, _target); } catch { return; }
            if (_logged.Add(lp.ToInt64()) && _verbose)
                MelonLogger.Msg("[RoomAvatarLimit] synchronizer _placementLimit: MaxSubAvatarCount " + cur + " -> " + _target);
        }

        // Fires on every client that receives the sync message; the push itself only runs on the
        // lobby owner / room creator (decided in PumpPush), and is re-armed on every new join.
        private static void SyncTriggerPostfix(object __instance)
        {
            try
            {
                if (__instance == null) return;
                if (Time.unscaledTime < _nextArm) return;

                // Only the lobby owner / room creator has authority to push the Sync Upserts.
                bool isOwner = false, isCreator = false;
                if (_miIsOwner != null)
                {
                    try { isOwner = _miIsOwner.Invoke(__instance, null) is bool b && b; } catch { }
                }
                if (_miIsCreator != null)
                {
                    try { isCreator = _miIsCreator.Invoke(__instance, null) is bool b2 && b2; } catch { }
                }
                bool authority = isOwner || isCreator;
                if (!authority && _miIsOwner != null && _miIsCreator != null) return;

                object items = _miGetAllItems.Invoke(__instance, null);
                int n = ListCount(items);
                if (n <= 0) return;

                PatchSyncLimit(__instance);

                _sync = __instance;
                _syncPtr = IntPtr.Zero;
                try { _syncPtr = ((Il2CppObjectBase)__instance).Pointer; } catch { }
                _items = items;
                _itemIndex = 0;
                _itemCount = n;
                _pass = 0;
                _modeDecided = false;
                _useDirect = false;
                _sentCount = 0;
                _failCount = 0;
                _nextItem = Time.unscaledTime + StartDelay;
                _nextArm = Time.unscaledTime + RearmDelay;
                MelonLogger.Msg("[RoomAvatarLimit] join -> re-pushing " + n + " sub-avatar(s), one Upsert each (owner=" + isOwner + " creator=" + isCreator + ")");
            }
            catch { }
        }

        private static void PumpPush()
        {
            if (_items == null) return;
            if (Time.unscaledTime < _nextItem) return;

            try
            {
                if (_itemIndex >= _itemCount)
                {
                    if (_pass == 0)
                    {
                        _pass = 1;
                        _itemIndex = 0;
                        _nextItem = Time.unscaledTime + SecondPassDelay;
                        return;
                    }
                    FinishPush();
                    return;
                }

                if (!_modeDecided)
                {
                    _modeDecided = true;
                    bool owner = false;
                    if (_miIsOwner != null)
                    {
                        object r = _miIsOwner.Invoke(_sync, null);
                        if (r is bool b) owner = b;
                    }
                    if (!owner && _miIsCreator != null)
                    {
                        try
                        {
                            object r2 = _miIsCreator.Invoke(_sync, null);
                            if (r2 is bool b2) owner = b2;
                        }
                        catch { }
                    }
                    _useDirect = owner && _miBroadcast != null && _listAdd != null && _opType != null;
                }

                object item = ListItem(_items, _itemIndex);
                _itemIndex++;
                if (item != null)
                {
                    PatchSyncLimit(_sync);
                    bool ok = false;
                    if (_useDirect) ok = TryDirectBroadcast(item);
                    if (!ok)
                    {
                        try
                        {
                            object op = _opType != null ? Enum.ToObject(_opType, 1) : (object)1;   // Upsert = 1
                            // One item per message: SendRequest builds an envelope from a single item,
                            // which is the only shape the receiver's Upsert branch accepts.
                            _miSendRequest.Invoke(_sync, new object[] { op, item });
                            ok = true;
                        }
                        catch { ok = false; }
                    }
                    if (ok) _sentCount++; else _failCount++;
                }
                _nextItem = Time.unscaledTime + ItemInterval;
            }
            catch (Exception ex)
            {
                _failCount++;
                MelonLogger.Warning("[RoomAvatarLimit] re-push: " + ex.Message);
                FinishPush();
            }
        }

        // Direct one-item Sync Upsert broadcast from the lobby owner/creator:
        //   revision++ ; Broadcast(PlacedSubAvatarOperation(1), new List<PlacedSubAvatarSyncItem>{ item })
        private static bool TryDirectBroadcast(object item)
        {
            try
            {
                Type lt = _itemListType ?? _items.GetType();
                object list = Activator.CreateInstance(lt);
                if (list == null) return false;
                _listAdd.Invoke(list, new object[] { item });

                if (_syncPtr != IntPtr.Zero)
                {
                    long rev = Marshal.ReadInt64(_syncPtr, SyncRevisionFieldOffset);
                    Marshal.WriteInt64(_syncPtr, SyncRevisionFieldOffset, rev + 1);
                }
                object op = Enum.ToObject(_opType, 1);   // Upsert = 1
                _miBroadcast.Invoke(_sync, new object[] { op, list });
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void FinishPush()
        {
            int sent = _sentCount, fail = _failCount;
            bool direct = _useDirect;
            _items = null;
            _itemIndex = 0;
            _itemCount = 0;
            _syncPtr = IntPtr.Zero;
            if (sent > 0 || fail > 0)
                MelonLogger.Msg("[RoomAvatarLimit] re-push " + (fail == 0 ? "done" : "partial") +
                    ": ok=" + sent + " fail=" + fail + (direct ? " (direct sync)" : " (request)"));
        }

        private static int ListCount(object list)
        {
            if (list == null) return 0;
            try
            {
                if (_listCountProp == null)
                    _listCountProp = list.GetType().GetProperty("Count",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (_listCountProp != null) return (int)_listCountProp.GetValue(list);
                if (_listCountMethod == null)
                {
                    foreach (MethodInfo m in list.GetType().GetMethods(
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                        if (m.Name == "get_Count" && m.GetParameters().Length == 0) { _listCountMethod = m; break; }
                }
                if (_listCountMethod != null) return (int)_listCountMethod.Invoke(list, null);
            }
            catch { }
            return 0;
        }

        private static object ListItem(object list, int index)
        {
            try
            {
                if (_listGetItem == null)
                {
                    Type lt = list.GetType();
                    foreach (MethodInfo m in lt.GetMethods(
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        if (m.Name == "get_Item" && m.GetParameters().Length == 1)
                        { _listGetItem = m; break; }
                    }
                    if (_listGetItem == null)
                    {
                        PropertyInfo p = lt.GetProperty("Item",
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (p != null) _listGetItem = p.GetGetMethod(true);
                    }
                }
                if (_listGetItem != null) return _listGetItem.Invoke(list, new object[] { index });
            }
            catch { }
            return null;
        }

        private static MethodInfo FindMethod(Type t, string name)
        {
            try
            {
                MethodInfo m = t.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (m != null) return m;
            }
            catch { }
            foreach (MethodInfo mm in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                if (mm.Name == name || mm.Name.Contains(name)) return mm;
            return null;
        }

        private static MethodInfo FindMethodNoArg(Type t, string name)
        {
            foreach (MethodInfo mm in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                if ((mm.Name == name || mm.Name.Contains(name)) && mm.GetParameters().Length == 0) return mm;
            return null;
        }

        private static Type FindType(string shortName)
        {
            if (_types.TryGetValue(shortName, out Type cached)) return cached;
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types; }
                catch { continue; }
                if (types == null) continue;
                foreach (Type t in types)
                {
                    if (t == null || t.Name != shortName) continue;
                    _types[shortName] = t;
                    return t;
                }
            }
            return null;
        }
    }
}
