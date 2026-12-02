namespace Clicky.Windows.Meeting;

/// <summary>
/// Labels one meeting's "Them" utterances "Speaker 1", "Speaker 2", ... by voice: each embedding joins the most similar
/// speaker so far (cosine similarity to that speaker's mean embedding) when it clears the threshold, else starts a new speaker.
/// Everything is in memory and goes with <see cref="Clear"/> or the clusterer itself; no names, no enrolment.
/// </summary>
internal sealed class SpeakerClusterer(float similarityThreshold = SpeakerClusterer.DefaultSimilarityThreshold)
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

    // Each speaker's sum of member embeddings: its cosine similarity is the same as its mean's, and adding is the update.
    private readonly List<float[]> speakerSums = [];
    private int previousLabel; // 0 until the first utterance.

    public int SpeakerCount => speakerSums.Count;

    /// <summary>
    /// The 1-based speaker of the next utterance. A null embedding (a piece too short to embed) goes to the previous
    /// utterance's speaker, or speaker 1 at the start, and changes no speaker.
    /// </summary>
    public int Assign(float[]? embedding)
    {
        int label;
        if (embedding is null) label = Math.Max(previousLabel, 1);
        else
        {
            (int bestSpeaker, float bestSimilarity) = (-1, float.MinValue);
            for (int speaker = 0; speaker < speakerSums.Count; speaker++)
            {
                float similarity = Cosine(speakerSums[speaker], embedding);
                if (similarity > bestSimilarity) (bestSpeaker, bestSimilarity) = (speaker, similarity);
            }
            if (bestSimilarity >= similarityThreshold) // Never true with no speakers yet.
            {
                Add(speakerSums[bestSpeaker], embedding);
                label = bestSpeaker + 1;
            }
            else
            {
                speakerSums.Add((float[])embedding.Clone());
                label = speakerSums.Count;
            }
        }
        previousLabel = label;
        return label;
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

    private static void Add(float[] sum, float[] embedding)
    {
        for (int index = 0; index < sum.Length; index++) sum[index] += embedding[index];
    }
}
