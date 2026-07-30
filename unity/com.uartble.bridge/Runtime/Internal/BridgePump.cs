using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace UartBle.Bridge.Internal
{
    /// <summary>
    /// Drains registered clients once per frame from the player loop, so a client
    /// raises its events on the main thread without the caller needing a
    /// MonoBehaviour anywhere.
    /// </summary>
    internal static class BridgePump
    {
        /// <summary>Marker type for our injected player loop system.</summary>
        struct UartBridgeUpdate { }

        static readonly List<UartBridgeClient> Clients = new List<UartBridgeClient>();
        static readonly List<UartBridgeClient> Snapshot = new List<UartBridgeClient>();
        static bool _installed;

        /// <summary>
        /// Domain reload is optional in play mode, so statics survive between
        /// sessions. Clear them before anything else runs.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetForPlayMode()
        {
            Clients.Clear();
            Snapshot.Clear();
            _installed = false;
        }

        internal static void Register(UartBridgeClient client)
        {
            Install();
            if (!Clients.Contains(client)) Clients.Add(client);
        }

        internal static void Unregister(UartBridgeClient client)
        {
            Clients.Remove(client);
        }

        static void Install()
        {
            if (_installed) return;

            var loop = PlayerLoop.GetCurrentPlayerLoop();
            var system = new PlayerLoopSystem
            {
                type = typeof(UartBridgeUpdate),
                updateDelegate = Tick,
            };

            for (int i = 0; i < loop.subSystemList.Length; i++)
            {
                if (loop.subSystemList[i].type != typeof(Update)) continue;

                var children = new List<PlayerLoopSystem>(
                    loop.subSystemList[i].subSystemList ?? Array.Empty<PlayerLoopSystem>());
                // The editor keeps an injected loop across play sessions, so clear
                // any leftover copy of ourselves before inserting.
                children.RemoveAll(child => child.type == typeof(UartBridgeUpdate));
                children.Insert(0, system);
                loop.subSystemList[i].subSystemList = children.ToArray();
                PlayerLoop.SetPlayerLoop(loop);
                _installed = true;
                return;
            }

            Debug.LogWarning(
                "[UartBridge] could not find the Update phase in the player loop; " +
                "call UartBridgeClient.Pump() yourself, or use UartBridgeBehaviour");
        }

        static void Tick()
        {
            if (Clients.Count == 0) return;

            // Copy first: a handler may connect or dispose a client mid-pump.
            Snapshot.Clear();
            Snapshot.AddRange(Clients);
            for (int i = 0; i < Snapshot.Count; i++)
            {
                Snapshot[i].Pump();
            }
            Snapshot.Clear();
        }
    }
}
