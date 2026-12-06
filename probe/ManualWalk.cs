using System;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Autonomy;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.Interfaces;
using Sims3.SimIFace;
using Sims3.UI;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private static ManualWalk sLocalManualWalk;
        static partial void PollLocalManualWalkTrial();
        static partial void ReadLocalManualWalkTrialInput(ManualWalk interaction, ref uint keys, ref Vector3 direction);

        private static void StopManualWalk()
        {
            if (sLocalManualWalk != null) sLocalManualWalk.ReleaseInput();
            sLocalManualWalk = null;
            ResetManualWalkWire();
            ManualWalkMotion.Reset();
        }

        private static void PublishManualWalkStairs()
        {
            if (sLocalManualWalk != null && sLocalManualWalk.TraversingPortal)
                sLocalManualWalk.PublishPose(false);
        }

        public sealed class ManualWalk : Interaction<Sim, Sim>
        {
            public static readonly InteractionDefinition Singleton = new Definition();
            private ulong mSim;
            private ulong mSource;
            private DateTime mNextPose;
            private DateTime mNextDiagnostic;
            private DateTime mNextPortalAttempt;
            private Vector3 mLastPosition;
            private Vector3 mLastForward;
            private Vector3 mPosition;
            private Vector3 mCameraHeading;
            private float mPeakAnimationDrift;
            private byte mLastGait = 255;
            private uint mKeys;
            private int mSteps;
            private int mRejectedSteps;
            private string mBlock;
            internal byte Gait { get; private set; }
            internal bool TraversingPortal { get; private set; }

            private sealed class Definition : InteractionDefinition<Sim, Sim, ManualWalk>
            {
                protected override string GetInteractionName(Sim actor, Sim target, InteractionObjectPair pair)
                { return ModText("Walk.Start"); }

                protected override bool Test(Sim actor, Sim target, bool autonomous, ref GreyedOutTooltipCallback tooltip)
                {
                    return PlayerModeEnabled && !autonomous && actor == target && actor.SimDescription != null &&
                        actor.Posture == actor.Standing && (!IsLocalPlayerSim(actor.SimDescription) || sLocalManualWalk == null);
                }
            }

            private bool Active()
            {
                return sNetworkWorldReady && !Cancelled && !MultiplayerSessionFailed && !Actor.HasBeenDestroyed &&
                    Actor.InWorld && !IsWireActionStopped(mSim, mSource);
            }

            private unsafe bool AcquireInput()
            {
                if (sBufferPtr == null || sLocalManualWalk != null || *(uint*)(sBufferPtr + 8380) != 0) return false;
                sLocalManualWalk = this;
                *(uint*)(sBufferPtr + 8376) = 0;
                *(uint*)(sBufferPtr + 8380) = 2;
                return true;
            }

            internal unsafe void ReleaseInput()
            {
                if (sLocalManualWalk != this) return;
                if (sBufferPtr != null && *(uint*)(sBufferPtr + 8380) == 2)
                {
                    *(uint*)(sBufferPtr + 8380) = 0;
                    *(uint*)(sBufferPtr + 8376) = 0;
                }
                sLocalManualWalk = null;
            }

            internal bool PublishPose(bool terminal)
            {
                Vector3 position = Actor.Position, forward = Actor.ForwardVector;
                DateTime now = DateTime.UtcNow;
                if (!terminal && (now < mNextPose || (Gait == 0 && mLastGait == 0 &&
                    position == mLastPosition && forward == mLastForward))) return true;
                if (!PublishManualWalkPose(mSim, mSource, position, forward, Gait, terminal)) return false;
                mNextPose = now.AddMilliseconds(80);
                mLastPosition = position;
                mLastForward = forward;
                mLastGait = Gait;
                return true;
            }

            private Vector3 ReadDirection(uint keys)
            {
                int ahead = ((keys & 1) != 0 ? 1 : 0) - ((keys & 2) != 0 ? 1 : 0);
                int right = ((keys & 8) != 0 ? 1 : 0) - ((keys & 4) != 0 ? 1 : 0);
                if (ahead == 0 && right == 0) return Vector3.Zero;
                Vector3 heading = CameraController.GetTarget() - CameraController.GetPosition();
                float length = (float)Math.Sqrt(heading.x * heading.x + heading.z * heading.z);
                if (length >= 0.01f) mCameraHeading = heading;
                else heading = mCameraHeading;
                Vector3 direction = new Vector3(heading.x * ahead + heading.z * right, 0f,
                    heading.z * ahead - heading.x * right);
                length = direction.Length();
                return length > 0.01f ? direction * (1f / length) : Vector3.Zero;
            }

            private void OwnerTick(ManualWalkAnimation animation, float elapsed)
            {
                RestoreLogicalPosition();
                mKeys = ReadDriveKeys();
                Vector3 direction = ReadDirection(mKeys);
                ReadLocalManualWalkTrialInput(this, ref mKeys, ref direction);
                Gait = 0;
                string blocked = null;
                if (direction.Length() > 0.5f)
                {
                    IStairs stairs;
                    bool up;
                    if (DateTime.UtcNow >= mNextPortalAttempt && ManualWalkMotion.TryFindStairs(Actor, direction, out stairs, out up))
                    {
                        animation.SetGait(0);
                        Gait = up ? (byte)3 : (byte)4;
                        int previousLevel = Actor.Level;
                        Log("manual walk stairs begin sim=" + mSim + " source=" + mSource +
                            " object=" + ((IGameObject)stairs).ObjectId + " up=" + up + " level=" + previousLevel + " position=" + Actor.Position);
                        PublishPose(false);
                        bool traversed;
                        TraversingPortal = true;
                        try { traversed = ManualWalkMotion.TraverseStairs(Actor, stairs, up); }
                        finally { TraversingPortal = false; }
                        mPosition = Actor.Position;
                        mNextPortalAttempt = DateTime.UtcNow.AddMilliseconds(traversed ? 350 : 650);
                        Gait = 0;
                        Log("manual walk stairs end sim=" + mSim + " source=" + mSource + " ok=" + traversed +
                            " level=" + previousLevel + "->" + Actor.Level + " position=" + Actor.Position);
                        mNextPose = DateTime.MinValue;
                    }
                    else
                    {
                        bool running = (mKeys & 2048) != 0;
                        float distance = elapsed * (running ? 3.6f : 1.65f);
                        int steps = Math.Max(1, (int)Math.Ceiling(distance / 0.12f));
                        Vector3 step = direction * (distance / steps);
                        for (int i = 0; i < steps; i++)
                        {
                            Vector3 next;
                            if (!ManualWalkMotion.TryStep(Actor, Actor.Position, step, direction, out next, out blocked))
                            { mRejectedSteps++; break; }
                            Actor.SetPosition(next);
                            mPosition = next;
                            mSteps++;
                            Gait = running ? (byte)2 : (byte)1;
                        }
                        Actor.SetForward(direction);
                        if (Gait == 0 && DateTime.UtcNow >= mNextPortalAttempt &&
                            (blocked == "wall" || blocked == "placement"))
                        {
                            mNextPortalAttempt = DateTime.UtcNow.AddMilliseconds(400);
                            animation.SetGait(0);
                            ObjectGuid door;
                            bool crossed;
                            Gait = 1;
                            TraversingPortal = true;
                            try { crossed = ManualWalkMotion.TryTraverseDoor(Actor, direction, out door); }
                            finally { TraversingPortal = false; Gait = 0; }
                            if (door != ObjectGuid.InvalidObjectGuid) mPosition = Actor.Position;
                            if (door != ObjectGuid.InvalidObjectGuid)
                                Log("manual walk door sim=" + mSim + " source=" + mSource + " object=" + door +
                                    " ok=" + crossed + " level=" + Actor.Level + " position=" + Actor.Position);
                        }
                    }
                }
                animation.SetGait(Gait);
                RestoreLogicalPosition();
                PublishPose(false);
                Diagnostic(blocked);
            }

            private void Diagnostic(string blocked)
            {
                DateTime now = DateTime.UtcNow;
                if (now >= mNextDiagnostic || blocked != mBlock)
                {
                    Log("manual walk sample sim=" + mSim + " source=" + mSource + " keys=" + mKeys +
                        " gait=" + Gait + " level=" + Actor.Level + " position=" + Actor.Position + " display=" + Actor.DisplayPosition +
                        " forward=" + Actor.ForwardVector + " steps=" + mSteps + " rejected=" + mRejectedSteps +
                        " blocked=" + (blocked ?? "none") + " peakAnimationDrift=" + mPeakAnimationDrift);
                    mNextDiagnostic = now.AddSeconds(1);
                    mBlock = blocked;
                }
            }

            private bool ReplicaTick(ManualWalkAnimation animation, float elapsed)
            {
                Vector3 position, forward;
                byte gait;
                bool terminal;
                if (!TryGetManualWalkPose(mSim, mSource, out position, out forward, out gait, out terminal)) return true;
                Vector3 gap = position - mPosition;
                float blend = terminal || gap.Length() > 5f ? 1f : Math.Min(1f, elapsed * 14f);
                if (gap.Length() > 0.005f || terminal) mPosition += gap * blend;
                if ((forward - Actor.ForwardVector).Length() > 0.005f) Actor.SetForward(forward);
                Gait = terminal ? (byte)0 : gait;
                animation.SetGait(Gait);
                RestoreLogicalPosition();
                Diagnostic(null);
                return !terminal;
            }

            private void RestoreLogicalPosition()
            {
                float difference = (Actor.Position - mPosition).Length();
                if (difference <= 0.003f) return;
                mPeakAnimationDrift = Math.Max(mPeakAnimationDrift, difference);
                Actor.SetPosition(mPosition);
            }

            protected override bool Run()
            {
                if (!PlayerModeEnabled || MultiplayerSessionFailed || Actor != Target || Actor.SimDescription == null ||
                    Actor.Posture != Actor.Standing) return false;
                bool owner = IsLocalPlayerSim(Actor.SimDescription);
                mSim = NetworkSimId(Actor.SimDescription);
                WireAction action = MatchWireMember(Actor, this);
                if (action == null || action.Id == 0) return false;
                mSource = action.Id;
                mPosition = Actor.Position;
                mCameraHeading = Actor.ForwardVector;
                if (owner && !AcquireInput()) return false;
                string reason = "action-stopped";
                try
                {
                    Log("manual walk begin sim=" + mSim + " source=" + mSource + " owner=" + owner +
                        " level=" + Actor.Level + " position=" + Actor.Position);
                    if (owner)
                        StyledNotification.Show(new StyledNotification.Format(ModText("Walk.Controls"),
                            StyledNotification.NotificationStyle.kGameMessagePositive));
                    using (ManualWalkAnimation animation = new ManualWalkAnimation(Actor, Log))
                    {
                        DateTime previous = DateTime.UtcNow;
                        while (Active())
                        {
                            Simulator.Sleep(0);
                            if (!Active()) break;
                            DateTime now = DateTime.UtcNow;
                            float elapsed = (float)(now - previous).TotalSeconds;
                            if (elapsed < 0.016f) continue;
                            previous = now;
                            elapsed = Math.Min(elapsed, 0.075f);
                            if (owner)
                            {
                                if ((ReadDriveKeys() & 16) != 0) { reason = "exit-key"; break; }
                                OwnerTick(animation, elapsed);
                                if ((mKeys & 16) != 0) { reason = "exit-key"; break; }
                            }
                            else if (!ReplicaTick(animation, elapsed)) { reason = "terminal-pose"; break; }
                        }
                    }
                    if (owner && Active())
                    {
                        RestoreLogicalPosition();
                        Gait = 0;
                        DateTime deadline = DateTime.UtcNow.AddMilliseconds(250);
                        while (!PublishPose(true) && Active() && DateTime.UtcNow < deadline) Simulator.Sleep(0);
                    }
                    return !MultiplayerSessionFailed && !Cancelled;
                }
                catch (ResetException) { reason = "reset"; throw; }
                catch (Exception error)
                {
                    reason = "error";
                    Log("manual walk error sim=" + mSim + " source=" + mSource + " " + error);
                    return false;
                }
                finally
                {
                    ReleaseInput();
                    if (owner && reason != "exit-key" && sNetworkWorldReady && !MultiplayerSessionFailed && !Actor.HasBeenDestroyed)
                    {
                        Gait = 0;
                        PublishPose(true);
                    }
                    Log("manual walk end sim=" + mSim + " source=" + mSource + " owner=" + owner +
                        " reason=" + reason + " steps=" + mSteps + " rejected=" + mRejectedSteps +
                        " level=" + (Actor.HasBeenDestroyed ? -1 : Actor.Level) + " position=" + mPosition +
                        " peakAnimationDrift=" + mPeakAnimationDrift);
                }
            }
        }
    }
}
