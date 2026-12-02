using System.Globalization;

namespace Clicky.Windows.Meeting;

/// <summary>
/// Labels one meeting's "Them" utterances "Speaker 1", "Speaker 2", ... by voice. Each embedding is compared (cosine) with every
/// speaker's centroid, the mean of its utterances weighted by their length:
/// <list type="bullet">
/// <item>at or above the join threshold it joins the closest speaker and moves that centroid;</item>
/// <item>below the new-speaker threshold, or below the join threshold from at least <see cref="MinimumNewSpeakerSeconds"/> of
/// speech, it starts a new speaker;</item>
/// <item>in between, from a shorter piece, it is labelled the closest speaker without moving its centroid: a short piece's
/// voice print is too noisy to found a speaker or shift one.</item>
/// </list>
/// Each decision is logged with its similarity scores (numbers only), to calibrate the thresholds on real calls. At the end,
/// <see cref="Regroup"/> merges speakers whose centroids turned out alike. Everything is in memory and goes with
/// <see cref="Clear"/> or the clusterer itself; no names, no enrolment.
/// </summary>
internal sealed class SpeakerClusterer(
    float similarityThreshold = SpeakerClusterer.DefaultSimilarityThreshold,
    float newSpeakerThreshold = SpeakerClusterer.DefaultNewSpeakerThreshold)
{
    /// <summary>
    /// Measured 2 Dec 2026 (MeetingSpeakerLiveTests, CAM++ on 36 synthetic voices: 8 Windows English voices and 28 Kokoro English
    /// voices, 8 sentences each, 2-5 s). Same-voice pairs: min 0.61, 1st percentile 0.67, median 0.84. Different-voice pairs:
    /// median 0.14, 99th percentile 0.55 (the max, 0.96, is Windows' Susan and Hazel, one voice engine). In 300 simulated meetings
    /// each of 2, 4 and 6 random voices, 0.60 labelled 100 / 98.8 / 98.4 % of utterances right (100 / 95 / 91 % of meetings
    /// perfect), and 99.5 / 98.4 / 98.0 % with every clip through a phone band. 0.50 merged similar voices (95.9 % right with 6);
    /// 0.70 split voices (85 % of 6-voice meetings perfect, 62 % by phone). Real voices vary more than synthetic ones: if one
    /// person shows up as two speakers, 0.55 measured 99.8 / 98.5 / 97.5 %.
    /// </summary>
    public const float DefaultSimilarityThreshold = 0.6f;

    /// <summary>
    /// Below this even a short piece is someone new: different synthetic voices had a median similarity of 0.14, and the same
    /// voice never scored under 0.61 (2-5 s clips). A starting point until real calls' logged scores say otherwise.
    /// </summary>
    public const float DefaultNewSpeakerThreshold = 0.35f;

    /// <summary>
    /// Speaker-verification error roughly doubles on 2 s clips against whole recordings (3D-Speaker ERes2NetV2: 0.61 % to 1.48 %
    /// EER), and a quick "yes" is shorter still: only this much speech may found a new speaker from an in-between score.
    /// </summary>
    public const double MinimumNewSpeakerSeconds = 2.0;

    // Each speaker's length-weighted sum of member embeddings: its cosine similarity is the same as its mean's.
    private readonly List<float[]> speakerSums = [];
    private int previousLabel; // 0 until the first utterance.

    public int SpeakerCount => speakerSums.Count;

    /// <summary>
    /// The 1-based speaker of the next utterance, <paramref name="seconds"/> long. A null embedding (a piece too short to embed)
    /// goes to the previous utterance's speaker, or speaker 1 at the start, and changes no speaker.
    /// </summary>
    public int Assign(float[]? embedding, double seconds)
    {
        int label;
        if (embedding is null) label = Math.Max(previousLabel, 1);
        else if (speakerSums.Count == 0) label = StartSpeaker(embedding, seconds);
        else
        {
            float[] similarities = [.. speakerSums.Select(sum => Cosine(sum, embedding))];
            float bestSimilarity = similarities.Max();
            int best = Array.IndexOf(similarities, bestSimilarity);
            string outcome;
            if (bestSimilarity >= similarityThreshold)
            {
                AddWeighted(speakerSums[best], embedding, seconds);
                (label, outcome) = (best + 1, "joined");
            }
            else if (bestSimilarity < newSpeakerThreshold || seconds >= MinimumNewSpeakerSeconds)
                (label, outcome) = (StartSpeaker(embedding, seconds), "new");
            else (label, outcome) = (best + 1, "short, labelled closest");
            string next = similarities.Length < 2 ? ""
                : string.Create(CultureInfo.InvariantCulture, $", next {similarities.Where((_, speaker) => speaker != best).Max():F2}");
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"Meeting speakers: {seconds:F1} s piece, best {bestSimilarity:F2} (Speaker {best + 1}){next}: {outcome}, Speaker {label}."));
        }
        previousLabel = label;
        return label;
    }

    /// <summary>
    /// After the call: merges speakers whose centroids are at least the join threshold alike (one person split into two while
    /// their voice print was still settling), closest pair first, and numbers the rest in order of first appearance. Returns
    /// each old speaker number's new one; the centroids are merged too.
    /// </summary>
    public IReadOnlyDictionary<int, int> Regroup()
    {
        int[] groupOf = [.. Enumerable.Range(0, speakerSums.Count)];
        List<int> groups = [.. groupOf];
        while (true)
        {
            (int keep, int merge, float similarity) = (-1, -1, float.MinValue);
            for (int first = 0; first < groups.Count; first++)
                for (int second = first + 1; second < groups.Count; second++)
                {
                    float pairSimilarity = Cosine(speakerSums[groups[first]], speakerSums[groups[second]]);
                    if (pairSimilarity > similarity) (keep, merge, similarity) = (groups[first], groups[second], pairSimilarity);
                }
            if (similarity < similarityThreshold) break; // Also ends with under two groups left.
            AddWeighted(speakerSums[keep], speakerSums[merge], 1);
            groups.Remove(merge);
            for (int speaker = 0; speaker < groupOf.Length; speaker++)
                if (groupOf[speaker] == merge) groupOf[speaker] = keep;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"Meeting speakers: Speaker {merge + 1} merged into Speaker {keep + 1} (centroids {similarity:F2} alike)."));
        }
        // Groups keep their earliest member as the key, so their order is the order speakers first appeared.
        Dictionary<int, int> newLabel = groups.Select((group, index) => (group, index)).ToDictionary(pair => pair.group, pair => pair.index + 1);
        return Enumerable.Range(0, groupOf.Length).ToDictionary(speaker => speaker + 1, speaker => newLabel[groupOf[speaker]]);
    }

    /// <summary>Drops every embedding: the next utterance is speaker 1 of a new meeting.</summary>
    public void Clear()
    {
        speakerSums.Clear();
        previousLabel = 0;
    }

    internal static float Cosine(float[] first, float[] second)
    {
        double dot = 0, firstSquares = 0, secondSquares = 0;
        for (int index = 0; index < first.Length; index++)
        {
            dot += first[index] * second[index];
            firstSquares += first[index] * first[index];
            secondSquares += second[index] * second[index];
        }
        return (float)(dot / Math.Sqrt(firstSquares * secondSquares));
    }

    private int StartSpeaker(float[] embedding, double seconds)
    {
        float[] sum = new float[embedding.Length];
        AddWeighted(sum, embedding, seconds);
        speakerSums.Add(sum);
        return speakerSums.Count;
    }

    private static void AddWeighted(float[] sum, float[] embedding, double weight)
    {
        for (int index = 0; index < sum.Length; index++) sum[index] += (float)(embedding[index] * weight);
    }
}
