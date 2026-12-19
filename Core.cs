using System;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using MelonLoader;
using UnityEngine;

[assembly: MelonInfo(typeof(RoomAvatarLimit.Core), "RoomAvatarLimit", "1.1.1", "XingMang")]
[assembly: MelonGame(null, null)]

namespace RoomAvatarLimit
{
    /// <summary>
    /// Raises the room "sub avatar" placement cap (the "N/M" shown by the drag-and-drop window,
    /// and the count the game validates incoming placements against).
    ///
    /// Facts (verified against dump_20261002 / GameAssembly disassembly):
    ///   * `Project.HomeScene.RoomScene.RoomAvatarPlacementLimit` holds
    ///     `readonly int &lt;MaxSubAvatarCount&gt;k__BackingField` at object offset 0x10 (set by `..ctor(int)`);
    ///   * `get_MaxRoomAvatarCount` is a unique method returning `MaxSubAvatarCount + 1`;
    ///   * `get_MaxSubAvatarCount` is an IL2CPP auto-getter folded onto the shared
    ///     "return field" thunk (RVA 0xCAD9F0, shared by hundreds of getters) => must NOT be patched.
    ///
    /// So we find a live limit instance (reachable from the room UI view / installer) and rewrite
    /// its backing field. A postfix on the unique `get_MaxRoomAvatarCount` is added as a safety net.
    ///
    /// v1.1.0 - make already-placed sub avatars visible to everyone (incl. unmodded players):
    ///   The full "snapshot" a new joiner pulls is validated by the RECEIVER against its own
    ///   `MaxSubAvatarCount` (1 in a multi room) and is dropped wholesale when over. A single-item
    ///   `Upsert` is NOT count-checked, but the receiver's Upsert branch requires the message to
    ///   hold EXACTLY ONE item. That is why v1.0.1's `Broadcast(Upsert, allItems)` (one message,
    ///   N items) did nothing. Correct path: on a join, send each placed sub avatar as its own
    ///   1-item message via `PlacedSubAvatarSynchronizer.SendRequest(Upsert, item)`.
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
        private static readonly string[] SyncTriggers = { "ReceiveRequest", "SendSnapshotTo", "SendRecoverySnapshotTo" };
        private static bool _syncPatched;
        private static int _syncTries;
        private static MethodInfo _miGetAllItems;
        private static MethodInfo _miSendRequest;
        private static MethodInfo _miIsOwner;
        private static Type _opType;
        private static object _sync;          // PlacedSubAvatarSynchronizer instance (owner side)
        private static object _items;         // List<PlacedSubAvatarSyncItem> being pushed
        private static PropertyInfo _listCountProp;
        private static MethodInfo _listGetItem;
        private static int _itemIndex;
        private static int _itemCount;
        private static float _nextItem;
        private static float _cooldownUntil;
        private const float ItemInterval = 0.1f;   // gap between the per-item sends
        private const float PushCooldown = 20f;    // at most one re-push burst per this many seconds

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
            MelonLogger.Msg("[RoomAvatarLimit] v1.1.1 loaded (max sub avatars = " + _target + ")");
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

        // ---------------------------------------------------------------- per-item re-push

        private static void SyncPatch()
        {
            if (_syncPatched || _harmony == null || _syncTries++ > 1200) return;
            Type t = FindType("PlacedSubAvatarSynchronizer");
            if (t == null) return;

            _miGetAllItems = FindMethod(t, "GetAllItems");
            _miSendRequest = FindMethod(t, "SendRequest");
            _miIsOwner = FindMethodNoArg(t, "IsCurrentLobbyOwner");
            if (_miGetAllItems == null || _miSendRequest == null) return;

            ParameterInfo[] ps = _miSendRequest.GetParameters();
            if (ps.Length == 2) _opType = ps[0].ParameterType;

            MethodInfo post = typeof(Core).GetMethod(nameof(SyncTriggerPostfix),
                BindingFlags.Static | BindingFlags.NonPublic);

            int patched = 0;
            for (int i = 0; i < SyncTriggers.Length; i++)
            {
                MethodInfo m = FindMethod(t, SyncTriggers[i]);
                if (m == null) continue;
                try { _harmony.Patch(m, postfix: new HarmonyMethod(post)); patched++; } catch { }
            }
            if (patched > 0)
            {
                _syncPatched = true;
                MelonLogger.Msg("[RoomAvatarLimit] patched " + patched + " sub-avatar sync trigger(s) for per-item re-push");
            }
        }

        // Fires on every client that receives the sync message; the push itself only runs on the
        // lobby owner (guarded in PumpPush), and the burst is throttled by PushCooldown.
        private static void SyncTriggerPostfix(object __instance)
        {
            try
            {
                if (Time.unscaledTime < _cooldownUntil) return;

                object items = _miGetAllItems.Invoke(__instance, null);
                int n = ListCount(items);
                if (n <= 0) return;

                _sync = __instance;
                _items = items;
                _itemIndex = 0;
                _itemCount = n;
                _cooldownUntil = Time.unscaledTime + PushCooldown;
                _nextItem = Time.unscaledTime + 0.4f;
                MelonLogger.Msg("[RoomAvatarLimit] join -> re-pushing " + n + " sub-avatar(s), one Upsert each");
            }
            catch { }
        }

        private static void PumpPush()
        {
            if (_items == null) return;
            if (Time.unscaledTime < _nextItem) return;

            try
            {
                if (_miIsOwner != null)
                {
                    object owner = _miIsOwner.Invoke(_sync, null);
                    if (owner is bool b && !b) { _items = null; return; }   // only the lobby owner pushes
                }

                if (_itemIndex >= _itemCount) { _items = null; return; }

                object item = ListItem(_items, _itemIndex);
                _itemIndex++;
                if (item != null)
                {
                    object op = _opType != null ? Enum.ToObject(_opType, 1) : (object)1;   // Upsert = 1
                    // One item per message: SendRequest builds an envelope from a single item,
                    // which is the only shape the receiver's Upsert branch accepts.
                    _miSendRequest.Invoke(_sync, new object[] { op, item });
                }
                _nextItem = Time.unscaledTime + ItemInterval;
            }
            catch (Exception ex)
            {
                _items = null;
                MelonLogger.Warning("[RoomAvatarLimit] re-push: " + ex.Message);
            }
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
            }
            catch { }
            return 0;
        }

        private static object ListItem(object list, int index)
        {
            try
            {
                if (_listGetItem == null)
                    _listGetItem = list.GetType().GetMethod("get_Item",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                        null, new[] { typeof(int) }, null);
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
