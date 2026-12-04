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
/// <see cref="Regroup"/> merges speakers whose centroids turned out alike. When the number of other people on the call is known
/// (<see cref="ExpectedSpeakers"/>), a borderline voice no longer founds a speaker past that number, and the end merges down to
/// it; a clearly different voice still does, and is announced (<see cref="SpeakerBeyondExpected"/>), since someone may have
/// joined. The user's corrections from the panel win: <see cref="Merge"/> makes two speakers one for the rest of the meeting,
/// and <see cref="Separate"/> founds a speaker the end never merges back into the one it was split from. Everything is in
/// memory and goes with <see cref="Clear"/> or the clusterer itself; no names.
/// </summary>
/// <summary>A speaker number, and an id when it is a guess the end of the meeting decides again.</summary>
internal readonly record struct SpeakerAssignment(int Speaker, int? UncertainId = null);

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

    /// <summary>
    /// Two speakers who each spoke at least this long and sound clearly different (below the new-speaker threshold) are two
    /// people, so the end never merges them to reach the expected number: that number may simply be out of date.
    /// </summary>
    public const double EstablishedSpeakerSeconds = 60;

    private volatile int expectedSpeakers;

    /// <summary>How many other voices the call has (people on the call minus the user); 0 when unknown. Set from any thread.</summary>
    public int ExpectedSpeakers
    {
        get => expectedSpeakers;
        set => expectedSpeakers = Math.Max(value, 0);
    }

    /// <summary>
    /// A clearly different voice was heard with all <see cref="ExpectedSpeakers"/> found. It is labelled the closest speaker and
    /// marked uncertain, not made a new one: on real calls one person's voice prints vary enough to look new (2 Dec 2026, a
    /// Teams call with 3 others gave 13 "new" voices). The meeting checks the screen; if someone joined, it raises the count.
    /// </summary>
    public event Action? VoiceBeyondExpected;

    // Each speaker's length-weighted sum of member embeddings: its cosine similarity is the same as its mean's. Null for a
    // speaker merged into another (Merge) or split off a line too short to fingerprint (Separate): no voice matches it.
    private readonly List<float[]?> speakerSums = [];
    // Speakers the user merged into another, by index, with the index of the speaker they became.
    private readonly Dictionary<int, int> mergedInto = [];
    // Pairs of speakers the user told apart (Separate), by index: the end never merges them.
    private readonly List<(int First, int Second)> keptApart = [];
    // Voices labelled the closest speaker while past the count, decided again by Regroup.
    private readonly List<float[]> uncertainVoices = [];
    private int[] uncertainFinalSpeakers = [];
    private readonly List<double> speakerSeconds = [];
    // Speakers a transcription service told apart itself (Enroll): never merged with one another.
    private readonly HashSet<int> confirmedSpeakers = [];
    private int previousLabel; // 0 until the first utterance.

    /// <summary>The speakers found, less those the user merged into another.</summary>
    public int SpeakerCount => speakerSums.Count - mergedInto.Count;

    /// <summary>The speaker of the next utterance (see <see cref="Classify"/>).</summary>
    public int Assign(float[]? embedding, double seconds) => Classify(embedding, seconds).Speaker;

    /// <summary>
    /// The 1-based speaker of the next utterance, <paramref name="seconds"/> long, and an id when that label is only a guess to
    /// decide again at the end (<see cref="UncertainFinalSpeakers"/>). A null embedding (a piece too short to embed) goes to the
    /// previous utterance's speaker, or speaker 1 at the start, and changes no speaker.
    /// </summary>
    public SpeakerAssignment Classify(float[]? embedding, double seconds)
    {
        int label;
        int? uncertainId = null;
        if (embedding is null) label = Math.Max(previousLabel, 1);
        else if (speakerSums.All(sum => sum is null)) label = StartSpeaker(embedding, seconds); // No voice to compare with yet.
        else
        {
            float[] similarities = [.. speakerSums.Select(sum => Similarity(sum, embedding))];
            float bestSimilarity = similarities.Max();
            int best = Array.IndexOf(similarities, bestSimilarity);
            string outcome;
            if (bestSimilarity >= similarityThreshold)
            {
                AddWeighted(speakerSums[best]!, embedding, seconds);
                (label, outcome) = (best + 1, "joined");
            }
            else if (bestSimilarity < newSpeakerThreshold && ExpectedSpeakers > 0 && SpeakerCount >= ExpectedSpeakers)
            {
                uncertainId = uncertainVoices.Count;
                uncertainVoices.Add(embedding);
                (label, outcome) = (best + 1, "clearly new but all expected speakers found, labelled closest for now (uncertain)");
                VoiceBeyondExpected?.Invoke();
            }
            else if (bestSimilarity < newSpeakerThreshold) (label, outcome) = (StartSpeaker(embedding, seconds), "new");
            else if (seconds < MinimumNewSpeakerSeconds) (label, outcome) = (best + 1, "short, labelled closest");
            else if (ExpectedSpeakers > 0 && SpeakerCount >= ExpectedSpeakers) (label, outcome) = (best + 1, "all expected speakers found, labelled closest");
            else (label, outcome) = (StartSpeaker(embedding, seconds), "new");
            float nextSimilarity = similarities.Where((_, speaker) => speaker != best).DefaultIfEmpty(float.NegativeInfinity).Max();
            string next = float.IsNegativeInfinity(nextSimilarity) ? "" // No other speaker with a voice print.
                : string.Create(CultureInfo.InvariantCulture, $", next {nextSimilarity:F2}");
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"Meeting speakers: {seconds:F1} s piece, best {bestSimilarity:F2} (Speaker {best + 1}){next}: {outcome}, Speaker {label}."));
        }
        if (label <= speakerSeconds.Count && uncertainId is null) speakerSeconds[label - 1] += seconds;
        previousLabel = label;
        return new SpeakerAssignment(label, uncertainId);
    }

    /// <summary>
    /// After <see cref="Regroup"/>: each uncertain voice's final speaker, by its id. It goes to the closest final speaker, or,
    /// when the count was raised since (someone joined) and it is clearly none of them, founds a new one.
    /// </summary>
    public IReadOnlyList<int> UncertainFinalSpeakers => uncertainFinalSpeakers;

    /// <summary>
    /// A new speaker that a transcription service told apart by its own speaker labels: always a new number, whatever the voice
    /// print says, since in Clicky's 3 Dec tests re-checking a service's speakers by voice only added speakers (ElevenLabs 6
    /// for 4 people). Their voice print still helps match a voice after a reconnect, and the end never merges two of them.
    /// </summary>
    public int Enroll(float[] embedding, double seconds)
    {
        int label = StartSpeaker(embedding, seconds);
        confirmedSpeakers.Add(label - 1);
        speakerSeconds[label - 1] += seconds;
        previousLabel = label;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Meeting speakers: {seconds:F1} s piece: Speaker {label} from the service's own labels."));
        return label;
    }

    /// <summary>
    /// The user said <paramref name="merged"/> is the same person as <paramref name="kept"/> (1-based): its voice joins the
    /// kept speaker's centroid, so their voice lands there from now on, and the merged number is never given again. Numbers
    /// the clusterer hasn't founded yet (a first speaker heard only in short pieces) are founded without a voice print.
    /// </summary>
    public void Merge(int merged, int kept)
    {
        EnsureSpeakers(Math.Max(merged, kept));
        (int from, int into) = (merged - 1, kept - 1);
        if (speakerSums[from] is { } sum) AddTo(into, sum, 1);
        speakerSums[from] = null;
        speakerSeconds[into] += speakerSeconds[from];
        if (confirmedSpeakers.Remove(from)) confirmedSpeakers.Add(into); // Still one the service named.
        foreach ((int speaker, int target) in mergedInto.ToArray())
            if (target == from) mergedInto[speaker] = into;
        mergedInto[from] = into;
        if (previousLabel == merged) previousLabel = kept;
        Console.WriteLine($"Meeting speakers: Speaker {merged} merged into Speaker {kept} by the user.");
    }

    /// <summary>
    /// The user said a line labelled <paramref name="apartFrom"/> was someone else: a new speaker from that line's voice print
    /// (null when it was too short to fingerprint), whom the end never merges back into <paramref name="apartFrom"/>. Returns
    /// its number.
    /// </summary>
    public int Separate(float[]? voicePrint, double seconds, int apartFrom)
    {
        EnsureSpeakers(apartFrom);
        int label = StartSpeaker(voicePrint, seconds);
        speakerSeconds[label - 1] += seconds;
        keptApart.Add((apartFrom - 1, label - 1));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Meeting speakers: a {seconds:F1} s line of Speaker {apartFrom} is someone else (user): Speaker {label}{(voicePrint is null ? ", no voice print" : "")}."));
        return label;
    }

    /// <summary>
    /// After the call: merges speakers whose centroids are at least the join threshold alike (one person split into two while
    /// their voice print was still settling), closest pair first. With <see cref="ExpectedSpeakers"/> set it then keeps merging
    /// the closest pair until that many are left, except two established, clearly different speakers. The rest are numbered in
    /// order of first appearance. Returns each old speaker number's new one; the centroids are merged too. Speakers the user
    /// merged start as one, and two the user told apart stay apart.
    /// </summary>
    public IReadOnlyDictionary<int, int> Regroup()
    {
        int[] groupOf = [.. Enumerable.Range(0, speakerSums.Count).Select(speaker => mergedInto.GetValueOrDefault(speaker, speaker))];
        List<int> groups = [.. Enumerable.Range(0, speakerSums.Count).Where(speaker => !mergedInto.ContainsKey(speaker))];
        while (true)
        {
            bool tooMany = ExpectedSpeakers > 0 && groups.Count > ExpectedSpeakers;
            (int keep, int merge, float similarity) = (-1, -1, float.MinValue);
            for (int first = 0; first < groups.Count; first++)
                for (int second = first + 1; second < groups.Count; second++)
                {
                    float pairSimilarity = Similarity(speakerSums[groups[first]], speakerSums[groups[second]]);
                    bool bothConfirmed = confirmedSpeakers.Contains(groups[first]) && confirmedSpeakers.Contains(groups[second]);
                    bool mayMerge = !bothConfirmed && !AreKeptApart(groups[first], groups[second], groupOf) &&
                        (pairSimilarity >= similarityThreshold || (tooMany && !AreTwoPeople(groups[first], groups[second], pairSimilarity)));
                    if (mayMerge && pairSimilarity > similarity) (keep, merge, similarity) = (groups[first], groups[second], pairSimilarity);
                }
            if (keep < 0) break; // Nothing alike enough, or under two groups left.
            AddWeighted(speakerSums[keep]!, speakerSums[merge]!, 1); // A pair without a voice print scores -inf: never picked.
            if (confirmedSpeakers.Contains(merge)) confirmedSpeakers.Add(keep); // The merged speaker is still one the service named.
            speakerSeconds[keep] += speakerSeconds[merge];
            groups.Remove(merge);
            for (int speaker = 0; speaker < groupOf.Length; speaker++)
                if (groupOf[speaker] == merge) groupOf[speaker] = keep;
            string reason = similarity >= similarityThreshold ? "alike" : $"alike enough, to reach {ExpectedSpeakers} speakers";
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"Meeting speakers: Speaker {merge + 1} merged into Speaker {keep + 1} (centroids {similarity:F2} {reason})."));
        }
        // Uncertain voices: the closest final speaker, or a new one while the (raised) count allows.
        int[] uncertainGroups = new int[uncertainVoices.Count];
        for (int uncertainId = 0; uncertainId < uncertainVoices.Count; uncertainId++)
        {
            float[] voice = uncertainVoices[uncertainId];
            int closest = groups.MaxBy(group => Similarity(speakerSums[group], voice));
            if (Similarity(speakerSums[closest], voice) < newSpeakerThreshold && groups.Count < ExpectedSpeakers)
            {
                closest = StartSpeaker(voice, 1) - 1;
                groups.Add(closest);
            }
            else AddTo(closest, voice, 1);
            uncertainGroups[uncertainId] = closest;
        }
        // Groups keep their earliest member as the key, so their order is the order speakers first appeared.
        Dictionary<int, int> newLabel = groups.Select((group, index) => (group, index)).ToDictionary(pair => pair.group, pair => pair.index + 1);
        uncertainFinalSpeakers = [.. uncertainGroups.Select(group => newLabel[group])];
        return Enumerable.Range(0, groupOf.Length).ToDictionary(speaker => speaker + 1, speaker => newLabel[groupOf[speaker]]);
    }

    /// <summary>Drops every embedding: the next utterance is speaker 1 of a new meeting.</summary>
    public void Clear()
    {
        speakerSums.Clear();
        uncertainVoices.Clear();
        uncertainFinalSpeakers = [];
        confirmedSpeakers.Clear();
        mergedInto.Clear();
        keptApart.Clear();
        speakerSeconds.Clear();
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

    /// <summary>A speaker without a voice print (the cosine is -inf) is never the closest to a voice.</summary>
    private static float Similarity(float[]? sum, float[]? embedding) =>
        sum is null || embedding is null ? float.NegativeInfinity : Cosine(sum, embedding);

    /// <summary>A speaker number in use before any voice founded it (a short first piece) is founded without a voice print.</summary>
    private void EnsureSpeakers(int count)
    {
        while (speakerSums.Count < count) StartSpeaker(null, 0);
    }

    private bool AreKeptApart(int firstGroup, int secondGroup, int[] groupOf) => keptApart.Any(pair =>
        (groupOf[pair.First] == firstGroup && groupOf[pair.Second] == secondGroup) || (groupOf[pair.First] == secondGroup && groupOf[pair.Second] == firstGroup));

    private int StartSpeaker(float[]? embedding, double seconds)
    {
        float[]? sum = null;
        if (embedding is not null) AddWeighted(sum = new float[embedding.Length], embedding, seconds);
        speakerSums.Add(sum);
        speakerSeconds.Add(0); // Assign adds this piece's length.
        return speakerSums.Count;
    }

    /// <summary>Both spoke a good while and sound clearly different: two people, whatever the expected count says.</summary>
    private bool AreTwoPeople(int first, int second, float similarity) => similarity < newSpeakerThreshold &&
        speakerSeconds[first] >= EstablishedSpeakerSeconds && speakerSeconds[second] >= EstablishedSpeakerSeconds;

    /// <summary>Adds a voice to a speaker's centroid, founding it when the speaker had no voice print yet.</summary>
    private void AddTo(int speaker, float[] embedding, double weight) => AddWeighted(speakerSums[speaker] ??= new float[embedding.Length], embedding, weight);

    private static void AddWeighted(float[] sum, float[] embedding, double weight)
    {
        for (int index = 0; index < sum.Length; index++) sum[index] += (float)(embedding[index] * weight);
    }
}
