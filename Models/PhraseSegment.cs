using System;
using System.Collections.Generic;

namespace SLSKDONET.Models
{
    /// <summary>
    /// Represents a detected structural segment of a track (e.g. Intro, Drop).
    /// </summary>
    public class PhraseSegment
    {
        private const string FallbackIntroColor = "#1E3A5F";
        private const string FallbackMainColor = "#6A0DAD";
        private const string FallbackOutroColor = "#708090";

        public string Label { get; set; } = string.Empty;
        public float Start { get; set; }
        public float Duration { get; set; }
        public int Bars { get; set; }
        public int Beats { get; set; }
        public float Confidence { get; set; }
        public string Color { get; set; } = string.Empty;
        /// <summary>Where the phrase came from: "User", "RekordboxPSSI" or "Heuristic"; empty when unknown.</summary>
        public string Source { get; set; } = string.Empty;

        /// <summary>Builds visual phrase segments from cues, falling back to a 3-part Intro/Main/Outro map.</summary>
        public static IReadOnlyList<PhraseSegment> BuildTimelineSegments(IReadOnlyList<OrbitCue> orderedCues, double duration)
        {
            if (orderedCues.Count == 0)
            {
                if (duration <= 0)
                    return Array.Empty<PhraseSegment>();

                var introEnd = Math.Max(8.0, duration * 0.15);
                var outroStart = Math.Max(introEnd, duration * 0.82);
                return new[]
                {
                    new PhraseSegment { Label = "Intro", Start = 0f, Duration = (float)Math.Max(4.0, introEnd), Color = FallbackIntroColor },
                    new PhraseSegment { Label = "Main", Start = (float)introEnd, Duration = (float)Math.Max(4.0, outroStart - introEnd), Color = FallbackMainColor },
                    new PhraseSegment { Label = "Outro", Start = (float)outroStart, Duration = (float)Math.Max(4.0, duration - outroStart), Color = FallbackOutroColor }
                };
            }

            var segments = new List<PhraseSegment>(orderedCues.Count);
            for (var i = 0; i < orderedCues.Count; i++)
            {
                var current = orderedCues[i];
                var nextTime = i < orderedCues.Count - 1
                    ? orderedCues[i + 1].Timestamp
                    : Math.Max(duration, current.Timestamp + 8.0);

                segments.Add(new PhraseSegment
                {
                    Label = string.IsNullOrWhiteSpace(current.Name) ? $"Cue {i + 1}" : current.Name,
                    Start = (float)Math.Max(0.0, current.Timestamp),
                    Duration = (float)Math.Max(2.0, nextTime - current.Timestamp),
                    Confidence = (float)Math.Clamp(current.Confidence, 0.0, 1.0),
                    Color = string.IsNullOrWhiteSpace(current.Color) ? FallbackOutroColor : current.Color
                });
            }

            return segments;
        }
    }
}
