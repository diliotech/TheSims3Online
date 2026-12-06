using System;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Objects.Vehicles;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    // Compiled only in the local camera comparison package.
    public partial class Bootstrap
    {
        private static readonly string[] sTrialViewNames = {
            "V0  LIVRE", "V1  BANCO NA CENA", "V2  TRAVA NO CARRO",
            "V3  TRAVA NO SIM", "V4  CAMERA POR TRECHOS", "V5  LATERAL DAS RODAS",
            "V6  MOVIMENTO DA CARROCERIA", "V7  CARRO E CAMERA NA CENA",
            "V8  BANCO REAL", "V9  BANCO REAL ATRASADO"
        };
        private static int sTrialViewMode;
        private static Vector3 sTrialShotCenter;
        private static CarOwnable sTrialViewCar;
        private static Vector3 sTrialSeatPrevious;
        private static bool sTrialSeatHasPrevious;
        private static int sTrialSeatSamples, sTrialSeatInvalid;
        private static DateTime sTrialSeatNextLog;
        static partial void SetInitialTrialView(ref bool free)
        {
#if !DRIVE_WHEEL_VALIDATION && !DRIVE_RENDER_VALIDATION
            free = true;
#endif
        }

        static partial void ResetLocalCameraModes(CarOwnable car)
        {
            ResetDriveCameraMotionTrial();
            sTrialViewCar = car;
            sTrialViewMode = 0;
            sTrialSeatHasPrevious = false;
        }

        static partial void CycleLocalCameraMode(CarOwnable car, ref bool follow, ref bool handled)
        {
#if DRIVE_WHEEL_VALIDATION || DRIVE_RENDER_VALIDATION
            // After the automated side view, both players use the normal three-mode UI.
            if (sCameraTrialCycleOverride < 0) return;
#endif
            handled = true;
            if (sTrialViewCar != car) ResetLocalCameraModes(car);
            ResetDriveCameraMotionTrial();
            sTrialViewMode = sCameraTrialCycleOverride >= 0 ? sCameraTrialCycleOverride :
                (sTrialViewMode + 1) % sTrialViewNames.Length;
            sCameraTrialCycleOverride = -1;
            sSegmentViewCar = null;
#if DRIVE_RENDER_VALIDATION
            if (sTrialViewMode == 8 || sTrialViewMode == 9)
            {
                SetPlayerDriveView(car, DriveView.Following, false, ref follow);
                if (sTrialViewMode == 8) StopDriveGraphicFollow();
                Log("LOCAL DRIVE CAMERA renderer follow=" + (sTrialViewMode == 9) + " car=" + car.ObjectId);
                return;
            }
#endif
            bool seatTrial = sTrialViewMode == 8 || sTrialViewMode == 9;
            SetDriveCameraMode(car, sTrialViewMode == 1 || sTrialViewMode == 6 ||
                sTrialViewMode == 7 || seatTrial, sTrialViewMode != 0);
            follow = sTrialViewMode != 0;
            sTrialSeatHasPrevious = false;
            sTrialSeatSamples = sTrialSeatInvalid = 0;
            sTrialSeatNextLog = DateTime.MinValue;
            if (seatTrial)
            {
                Vector3 seat; Matrix44 matrix; Slot slot; string reason;
                if (TryReadTrialSeat(car, out seat, out matrix, out slot, out reason))
                {
                    Vector3 correction = sDriveCameraSample - seat;
                    sDriveCameraEyeOffset += correction;
                    sDriveCameraAimOffset += correction;
                    sDriveCameraSample = seat;
                    sTrialSeatPrevious = seat;
                    sTrialSeatHasPrevious = true;
                    Log("LOCAL DRIVE SEAT initial mode=" + sTrialViewMode + " slot=" + slot +
                        " matrixPos=" + matrix.pos + " position=" + seat +
                        " relation=" + TrialSeatRelation(car, seat, matrix) +
                        " deltaCar=" + (seat - car.Position));
                }
                else Log("LOCAL DRIVE SEAT initial INVALID mode=" + sTrialViewMode + " reason=" + reason);
            }
            ObjectGuid target = car.ObjectId;
            if (sTrialViewMode == 2 || sTrialViewMode == 3)
            {
                Sim driver = car.Driver;
                if (sTrialViewMode == 3 && driver != null) target = driver.ObjectId;
                CameraController.Lock(target, new Vector3(0f, 1f, 0f),
                    CameraController.GetZoom(), CameraController.GetPitchDegrees(),
                    CameraController.GetYawDegrees(), 0f);
            }
            else if (sTrialViewMode == 4 || sTrialViewMode == 5) FrameLocalCameraShot(car);
            else if (sTrialViewMode == 7) PairDriveCameraWithCar(car);
            else if (sTrialViewMode == 6)
            {
                // The camera tracks the world pose independently of the joint under test.
                Vector3 origin = car.DisplayPosition;
                Vector3 correction = sDriveCameraSample - origin;
                sDriveCameraEyeOffset += correction;
                sDriveCameraAimOffset += correction;
                sDriveCameraSample = origin;
                sDriveCameraUseSeatSlot = false;
                if (!ActivateDriveCameraMotionTrial(car)) Log("LOCAL DRIVE CAMERA motion unavailable");
            }
            SetDriveRadioBanner(sTrialViewNames[sTrialViewMode]);
            Log("LOCAL DRIVE CAMERA select mode=" + sTrialViewMode + " label=" +
                sTrialViewNames[sTrialViewMode] + " car=" + car.ObjectId + " driver=" +
                (car.Driver == null ? "none" : car.Driver.ObjectId.ToString()) + " lockTarget=" +
                ((sTrialViewMode == 2 || sTrialViewMode == 3) ? target.ToString() : "none") +
                " seatSlot=" + (sTrialViewMode == 1 && sDriveCameraUseSeatSlot));
        }

        private static bool TryReadTrialSeat(CarOwnable car, out Vector3 position,
            out Matrix44 matrix, out Slot slot, out string reason)
        {
            position = Vector3.Zero;
            matrix = new Matrix44();
            slot = Slot.None;
            reason = "none";
            try
            {
                Sim driver = car.Driver;
                if (driver == null) { reason = "no-driver"; return false; }
                SittingInVehicle posture = driver.Posture as SittingInVehicle;
                if (posture == null || posture.Container != car)
                { reason = "not-seated"; return false; }
                slot = posture.SeatSlot;
                if (slot == Slot.None) { reason = "slot-none"; return false; }
                if (slot != car.DriverSlot) { reason = "slot-not-driver:" + slot; return false; }
                matrix = Slots.GetMatrixOfSlot(car.ObjectId, slot);
                position = car.GetPositionOfSlot(slot);
                Vector3 matrixPosition = matrix.pos.V3;
                float rightLength = matrix.right.V3.Length();
                float upLength = matrix.up.V3.Length();
                float atLength = matrix.at.V3.Length();
                if (rightLength < 0.5f || rightLength > 2f ||
                    upLength < 0.5f || upLength > 2f ||
                    atLength < 0.5f || atLength > 2f)
                { reason = "matrix-basis-invalid:" + rightLength + "," + upLength + "," + atLength; return false; }
                if (!DriveWorldPointValid(position) ||
                    (position - car.Position).Length() >= 4f)
                { reason = "position-outside-car:" + position; return false; }
                if (float.IsNaN(matrixPosition.x) || float.IsNaN(matrixPosition.y) ||
                    float.IsNaN(matrixPosition.z))
                { reason = "matrix-nan"; return false; }
                reason = "valid";
                return true;
            }
            catch (Exception error)
            { reason = error.GetType().Name + ":" + error.Message; return false; }
        }

        private static string TrialSeatRelation(CarOwnable car, Vector3 position, Matrix44 matrix)
        {
            Vector3 matrixPosition = matrix.pos.V3;
            float matrixToSeat = (matrixPosition - position).Length();
            float matrixToCar = (matrixPosition - car.Position).Length();
            string space = matrixToSeat < 0.15f ? "world" :
                matrixToCar > 4f && matrixPosition.Length() < 4f ? "local" : "ambiguous";
            return space + " matrixToSeat=" + matrixToSeat +
                " matrixToCar=" + matrixToCar +
                " seatToDisplay=" + (position - car.DisplayPosition).Length() +
                " matrixAt=" + matrix.at + " matrixUp=" + matrix.up;
        }

        static partial void PresentLocalSeatCameraPose(CarOwnable car, ref bool presented)
        {
#if DRIVE_RENDER_VALIDATION
            return;
#else
            if (sTrialViewCar != car || (sTrialViewMode != 8 && sTrialViewMode != 9)) return;
            presented = true; // An invalid seat must not silently fall back to DisplayPosition.
            Vector3 position; Matrix44 matrix; Slot slot; string reason;
            bool valid = TryReadTrialSeat(car, out position, out matrix, out slot, out reason);
            if (!valid) { sTrialSeatInvalid++; sTrialSeatHasPrevious = false; }
            else
            {
#if DRIVE_FRAME_VALIDATION
                // Both passes use the same current seat; the rendering condition changes externally.
                bool mayPresent = true;
                Vector3 cameraSample = position;
#else
                bool mayPresent = sTrialViewMode == 8 || sTrialSeatHasPrevious;
                Vector3 cameraSample = sTrialViewMode == 9 && sTrialSeatHasPrevious ?
                    sTrialSeatPrevious : position;
#endif
                if (mayPresent)
                {
                    CameraController.SetPositionAndTarget(cameraSample + sDriveCameraEyeOffset,
                        cameraSample + sDriveCameraAimOffset);
                    sDriveCameraSample = cameraSample;
                    sDriveCameraUiSamples++;
                }
                sTrialSeatPrevious = position;
                sTrialSeatHasPrevious = true;
                sTrialSeatSamples++;
            }
            DateTime now = DateTime.UtcNow;
            if (now < sTrialSeatNextLog) return;
            sTrialSeatNextLog = now.AddSeconds(1);
            Log("LOCAL DRIVE SEAT ui mode=" + sTrialViewMode + " valid=" + valid +
                " reason=" + reason + " slot=" + slot + " samples=" + sTrialSeatSamples +
                " invalid=" + sTrialSeatInvalid + " matrixPos=" + matrix.pos +
                " position=" + position + " car=" + car.Position +
                " display=" + car.DisplayPosition + " cameraSample=" + sDriveCameraSample +
                " relation=" + (valid ? TrialSeatRelation(car, position, matrix) : "none"));
#endif
        }

        private static void FrameLocalCameraShot(CarOwnable car)
        {
            Vector3 p = car.DisplayPosition, f = car.ForwardVector;
            sTrialShotCenter = p;
            if (sTrialViewMode == 5)
            {
                CameraController.SetPositionAndTarget(
                    new Vector3(p.x + f.z * 8f, p.y + 2f, p.z - f.x * 8f),
                    new Vector3(p.x, p.y + 0.7f, p.z));
            }
            else FrameDriveSegment(car);
        }

        static partial void MaintainLocalCameraMode(CarOwnable car, ref bool handled)
        {
#if DRIVE_RENDER_VALIDATION
            // These passes use the production three-mode controller throughout.
            return;
#else
            if (sTrialViewCar != car || sTrialViewMode < 2) return;
            // The two native locks own their camera; the fixed shots move only
            // when the car has left its previous framing.
            handled = true;
            if (sTrialViewMode == 6) UpdateDriveCameraMotionTrial(car);
            if (sTrialViewMode == 4 || sTrialViewMode == 5)
            {
                float threshold = sTrialViewMode == 5 ? 3f : 12f;
                if ((car.DisplayPosition - sTrialShotCenter).Length() >= threshold)
                    FrameLocalCameraShot(car);
            }
#endif
        }
    }
}
