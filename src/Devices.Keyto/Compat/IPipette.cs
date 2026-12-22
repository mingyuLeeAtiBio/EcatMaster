using BioCore.Models;

namespace Pipette.Core.Models
{
    public interface IPipette : IComponent
    {
        public enum PipetteProperty
        {
            ALL,
            TipExist,
            PositionZ,
            Volume,
            Spacing,
        }

        int TipCount { get; }
        bool[] CurrentTipExist { get; }
        int[] CurrentPositionZ { get; }
        int[] CurrentVolume { get; }
        int CurrentSpacing { get; }
        int MaxVelocityZ { get; }
        int MaxVolume { get; }
        int MaxSpacing { get; }
        int MaxVelocityLiquid { get; }

        bool Start();
        bool End();
        bool Restart();
        void Reset();
        void Stop();
        bool InitializeSpace();
        bool InitializeZAxis();
        bool InitializeADP();
        bool UpdateProperty(PipetteProperty pipetteInfo = PipetteProperty.ALL);
        bool SetPipetteSpacing(int interval, int velocity);
        bool Aspirate(bool[] tips, int volume, int velocity, int cutoffVelocity = 10);
        bool Dispense(bool[] tips, int volume, int velocity, int cutoffVelocity = 10, int reAspirateVolume = 0);
        bool WasteLiquid(bool[] tips, int velocity, int cutoffVelocity = 10);
        bool PickupTip(bool[] tips, int velocity, int maxZPosition, int pickupPercent = 100);
        bool EjectTip(bool[] tips, int velocity);
        bool StopMoveZ(bool[] tipsAll);
        bool MoveZPosition(bool[] tips, int position, int velocityZ);
        bool MoveZDown(bool[] tips, int relativeDistance, int velocity, int maxZPosition);
        bool MoveZUp(bool[] tips, int relativeDistance, int velocity, int minZPosition);
        bool MoveDownZAndAspirate(bool[] tips, int[] targetMaxZ, int targetVelocityZ, int volum, int velocityLiquid);
        bool MoveUpZAndDispense(bool[] tips, int[] surfaceZ, int surfaceVelocityZ, int volum, int velocityLiquid);
        bool LiquidLevelDetect(bool[] tips, int targetMaxZ, int targetVelocityZ, int detectVelocity, int detectDepth);

        // 대기 함수들
        bool WaitADPDone(bool[] tips, int timeoutMs = 10000);
        bool WaitZAxisDone(bool[] tips, int timeoutMs = 20000);
        bool WaitSpaceDone(int timeoutMs = 10000);
    }
}
