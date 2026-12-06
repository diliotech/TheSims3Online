using System;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.CAS;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    internal sealed class ManualWalkAnimation : IDisposable
    {
        private const string ActorName = "x";
        private const string RestState = "EnterExit";
        private readonly Sim mActor;
        private readonly Action<string> mLog;
        private StateMachineClient mLoop;
        private byte mGait;

        public ManualWalkAnimation(Sim actor, Action<string> log = null)
        {
            mActor = actor;
            mLog = log;
        }

        public void SetGait(byte gait)
        {
            if (mGait == gait) return;
            StopLoop();
            mGait = gait;
            if (gait == 0 || mActor == null || mActor.HasBeenDestroyed) return;

            try
            {
                string clip = FindClip(mActor.SimDescription, gait);
                if (clip == null)
                {
                    WriteLog("missing clip gait=" + gait);
                    return;
                }

                // Base-game graph also used by EA's looping animation debug interaction.
                // Requesting without a yield keeps the simulation step and replica pump independent.
                mLoop = StateMachineClient.Acquire(mActor.ObjectId, "single_looping_animation", AnimationPriority.kAPNormalPlus, false);
                mLoop.SetActor(ActorName, mActor);
                mLoop.EnterState(ActorName, RestState);
                mLoop.SetParameter("AnimationClip", clip, ProductVersion.BaseGame);
                if (mLog != null)
                {
                    bool entered = false;
                    mLoop.AddPersistentStateEnteredEventHandler("Animate", delegate(StateMachineClient machine, IEvent evt)
                    {
                        if (entered || machine != mLoop) return;
                        entered = true;
                        WriteLog("entered gait=" + gait + " clip=" + clip);
                    });
                }
                mLoop.RequestState(false, ActorName, "Animate");
                WriteLog("requested gait=" + gait + " clip=" + clip);
            }
            catch (ResetException) { throw; }
            catch (Exception exception)
            {
                WriteLog("start failed gait=" + gait + " error=" + exception);
                StopLoop();
            }
        }

        private static string FindClip(SimDescription description, byte gait)
        {
            if (description == null || !description.IsHuman) return null;
            string prefix = description.Child ? "c" : description.Teen ? "t" : description.Elder ? "e" : "a";
            if (gait == 3 || gait == 4)
            {
                string actorPrefix = description.Child ? "c2o" : "a2o";
                return FirstClip(actorPrefix + (gait == 3 ? "_stairs_up_R_x" : "_stairs_down_R_x"));
            }

            string motion = gait == 2 ? "run" : "walk";
            string gender = description.IsFemale ? "female" : "male";
            return FirstClip(prefix + "_" + gender + "_" + motion, prefix + "_" + motion + "_" + gender,
                prefix + "_" + motion, prefix == "c" ? null : "a_" + gender + "_" + motion);
        }

        private static string FirstClip(params string[] names)
        {
            foreach (string name in names)
                if (name != null && Animation.ClipExists(name, ProductVersion.BaseGame)) return name;
            return null;
        }

        private void StopLoop()
        {
            StateMachineClient loop = mLoop;
            mLoop = null;
            if (loop == null) return;

            try { loop.Dispose(); }
            catch (ResetException) { throw; }
            catch (Exception exception) { WriteLog("stop failed gait=" + mGait + " error=" + exception); }
            WriteLog("stop gait=" + mGait);
        }

        private void WriteLog(string detail)
        {
            if (mLog != null) mLog("manual walk animation actor=" + mActor.ObjectId + " " + detail);
        }

        public void Dispose()
        {
            SetGait(0);
        }
    }
}
