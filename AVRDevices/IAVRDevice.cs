namespace HTPCAVRVolume.AVRDevices
{
    interface IAVRDevice
    {
        // True if known on (main zone), false if known off/standby, null if unknown/untracked.
        bool? IsPoweredOn { get; }

        void VolUp();
        void VolDown();
        void ToggleMute();
        void PowerOn();
        void PowerOff();
    }
}