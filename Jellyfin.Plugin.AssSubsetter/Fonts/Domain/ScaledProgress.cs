using System;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

/// <summary>Maps the progress of one step, from zero to one hundred, onto its share of the whole operation.</summary>
/// <param name="target">Receives the progress of the whole operation.</param>
/// <param name="minimum">The progress of the whole operation when the step starts.</param>
/// <param name="maximum">The progress of the whole operation when the step ends.</param>
internal sealed class ScaledProgress(IProgress<double> target, double minimum, double maximum) : IProgress<double>
{
    public void Report(double value)
    {
        if (double.IsFinite(value))
        {
            target.Report(minimum + ((maximum - minimum) * Math.Clamp(value, 0, 100) / 100));
        }
    }
}
