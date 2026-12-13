namespace BossMod.Autorotation;

internal static class RotationModuleManager
{
    public static readonly AutorotationConfig Config = new();
}

internal sealed class AutorotationConfig
{
    public bool ClearPresetOnDeath;
    public readonly ModifiedEvent Modified = new();

    internal sealed class ModifiedEvent
    {
        public int Count;
        public void Fire() => Count++;
    }
}
