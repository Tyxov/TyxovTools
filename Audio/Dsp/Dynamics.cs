// c:\Users\Administrator\source\repos\TyxovTools\TyxovTools\Audio\Dsp\Dynamics.cs
namespace TyxovTools.Audio.Dsp;

/// <summary>
/// Waveshaping helpers shared by the voice that need grit. The soft clip rounds the
/// tops off gently so loud input sounds compressed rather than torn, which is what
/// the radio and megaphone voices ride on; the hard clip is the harsher squaring used
/// to summon the demon.
/// </summary>
internal static class Saturation
{
    /// <summary>A smooth, limited curve — loud stays loud but never clips square.</summary>
    public static float Soft(float sample) => MathF.Tanh(sample);

    /// <summary>Clamps to the given ceiling, producing the buzz of a squared wave.</summary>
    public static float Hard(float sample, float limit) =>
        sample < -limit ? -limit : (sample > limit ? limit : sample);
}
