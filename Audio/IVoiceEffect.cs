// c:\Users\Administrator\source\repos\TyxovTools\TyxovTools\Audio\IVoiceEffect.cs
using NAudio.Wave;

namespace TyxovTools.Audio;

/// <summary>
/// A single voice transformation. Every effect is also an <see cref="ISampleProvider"/>
/// so it drops straight into the NAudio pipeline, and it exposes the two controls
/// the deck owns live (the dry/wet Amount and the pitch offset) plus a stable Name
/// the catalogue and the preset list are keyed on. Keeping these three on the
/// interface is what lets <see cref="EffectCatalog"/> hand the UI an object it can
/// drive without ever knowing which concrete voice it is holding.
/// </summary>
public interface IVoiceEffect : ISampleProvider
{
    /// <summary>Dry/wet blend of the effect: 0 is the untouched input, 100 is fully processed.</summary>
    float Amount { get; set; }

    /// <summary>Pitch offset in semitones. Zero means the pitch shifter is bypassed entirely.</summary>
    float PitchSemitones { get; set; }

    /// <summary>The catalogue name of this voice, e.g. "Robot".</summary>
    string Name { get; }
}
