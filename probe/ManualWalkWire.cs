using System;
using System.Collections.Generic;
using Sims3.Gameplay.CAS;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const uint ManualWalkPoseStart = 0xffffffda, ManualWalkPoseFinish = 0xffffffdb;
        private const uint ManualWalkTerminal = 0x80000000;
        private static uint sManualWalkSequence;
        private static readonly Dictionary<ulong, ManualWalkPose> sManualWalkPoses = new Dictionary<ulong, ManualWalkPose>();

        private sealed class ManualWalkPose
        {
            public ulong Source, PendingSource;
            public uint Header, PendingHeader, PendingX;
            public Vector3 Position, Forward;
            public byte Gait;
        }

        private static void ResetManualWalkWire()
        {
            sManualWalkSequence = 0;
            sManualWalkPoses.Clear();
        }

        private static unsafe bool PublishManualWalkPose(ulong sim, ulong source, Vector3 position, Vector3 forward, byte gait, bool terminal)
        {
            if (source == 0 || !sPlayerRegistrationPublished || !PlayerStateVectorsValid(position, forward) ||
                forward.x * forward.x + forward.z * forward.z < 0.25f || gait > 4)
                return false;
            double angle = Math.Atan2(forward.x, forward.z);
            uint heading = (uint)((int)Math.Round(angle * (65536.0 / (2.0 * Math.PI))) & 0xffff);
            uint x = *(uint*)&position.x, y = *(uint*)&position.y, z = *(uint*)&position.z;
            lock (sPublishLock)
            {
                if (!CanPublishCount(2U)) return false;
                sManualWalkSequence = (sManualWalkSequence + 1) & ~ManualWalkTerminal;
                if (sManualWalkSequence == 0) sManualWalkSequence = 1;
                ulong header = (ulong)(sManualWalkSequence | (terminal ? ManualWalkTerminal : 0U)) << 32;
                if (!PublishSharedLocked(ManualWalkPoseStart, sim, source, header | x) ||
                    !PublishSharedLocked(ManualWalkPoseFinish, sim, ((ulong)z << 32) | y, header | ((uint)gait << 16) | heading))
                    throw new InvalidOperationException("manual walk pose publication failed after reservation");
            }
            return true;
        }

        private static unsafe void ReceiveManualWalkPose(uint type, ulong sim, ulong first, ulong second)
        {
            if (!PlayerModeEnabled || sim <= PlayerNetworkBase || sim > PlayerNetworkBase + 2) return;
            SimDescription description = FindNetworkSim(sim);
            if (description != null && IsLocalPlayerSim(description)) return;
            uint header = (uint)(second >> 32);
            uint sequence = header & ~ManualWalkTerminal;
            if (sequence == 0) return;
            ManualWalkPose pose;
            if (!sManualWalkPoses.TryGetValue(sim, out pose))
            {
                if (type != ManualWalkPoseStart) return;
                pose = new ManualWalkPose();
                sManualWalkPoses.Add(sim, pose);
            }
            if (type == ManualWalkPoseStart)
            {
                uint previous = pose.Header & ~ManualWalkTerminal;
                uint distance = (sequence - previous) & ~ManualWalkTerminal;
                if (first == 0 || !WireSourceIncarnationCurrent(sim, first) ||
                    (pose.Source == first && ((pose.Header & ManualWalkTerminal) != 0 || distance == 0 || distance >= 0x40000000))) return;
                pose.PendingSource = first;
                pose.PendingHeader = header;
                pose.PendingX = (uint)second;
                return;
            }
            if (pose.PendingHeader != header || !WireSourceIncarnationCurrent(sim, pose.PendingSource)) return;
            pose.PendingHeader = 0;
            uint x = pose.PendingX, y = (uint)first, z = (uint)(first >> 32), gait = (uint)second >> 16;
            Vector3 position = new Vector3(*(float*)&x, *(float*)&y, *(float*)&z);
            if (gait > 4 || !PlayerStateFinite(position.x) || !PlayerStateFinite(position.y) || !PlayerStateFinite(position.z)) return;
            double angle = (second & 0xffffUL) * (2.0 * Math.PI / 65536.0);
            bool terminal = (header & ManualWalkTerminal) != 0;
            if (pose.Source != pose.PendingSource || pose.Gait != gait || terminal)
                Log("manual walk pose received sim=" + sim + " source=" + pose.PendingSource + " seq=" + sequence +
                    " gait=" + gait + " terminal=" + terminal + " position=" + position);
            pose.Source = pose.PendingSource;
            pose.Header = header;
            pose.Position = position;
            pose.Forward = new Vector3((float)Math.Sin(angle), 0f, (float)Math.Cos(angle));
            pose.Gait = (byte)gait;
        }

        private static bool TryGetManualWalkPose(ulong sim, ulong source, out Vector3 position, out Vector3 forward, out byte gait, out bool terminal)
        {
            ManualWalkPose pose;
            if (sManualWalkPoses.TryGetValue(sim, out pose) && pose.Source == source && pose.Header != 0)
            {
                position = pose.Position;
                forward = pose.Forward;
                gait = pose.Gait;
                terminal = (pose.Header & ManualWalkTerminal) != 0;
                return true;
            }
            position = forward = Vector3.Zero;
            gait = 0;
            terminal = false;
            return false;
        }
    }
}
