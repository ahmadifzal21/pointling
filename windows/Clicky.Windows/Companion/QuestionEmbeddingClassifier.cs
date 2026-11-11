using Clicky.Windows.AI;

namespace Clicky.Windows.Companion;

/// <summary>
/// Nearest-centroid simple/complex classifier over sentence embeddings of labelled example questions: a question is complex
/// when it is closer (cosine) to the complex examples' mean than to the simple examples' mean, by more than the threshold.
/// </summary>
internal sealed class QuestionEmbeddingClassifier
{
    private readonly Func<string, float[]> embed;
    private readonly float[] complexCentroid;
    private readonly float[] simpleCentroid;
    private readonly double threshold;

    public QuestionEmbeddingClassifier(Func<string, float[]> embed, IEnumerable<(string Question, bool IsComplex)> examples, double threshold = 0)
    {
        this.embed = embed;
        this.threshold = threshold;
        List<(float[] Embedding, bool IsComplex)> embedded = examples.Select(example => (embed(example.Question), example.IsComplex)).ToList();
        complexCentroid = Mean(embedded.Where(example => example.IsComplex).Select(example => example.Embedding).ToList());
        simpleCentroid = Mean(embedded.Where(example => !example.IsComplex).Select(example => example.Embedding).ToList());
    }

    /// <returns>Whether the question is complex, and the score (similarity to complex minus to simple) for the log line.</returns>
    public (bool IsComplex, double Score) Classify(string question)
    {
        float[] embedding = embed(question);
        double score = Dot(embedding, complexCentroid) - Dot(embedding, simpleCentroid);
        return (score > threshold, score);
    }

    private static float[] Mean(IReadOnlyList<float[]> embeddings)
    {
        if (embeddings.Count == 0) throw new ArgumentException("Each label needs at least one example question.");
        float[] mean = new float[embeddings[0].Length];
        foreach (float[] embedding in embeddings)
            for (int dimension = 0; dimension < mean.Length; dimension++) mean[dimension] += embedding[dimension] / embeddings.Count;
        return mean;
    }

    private static double Dot(float[] left, float[] right)
    {
        double sum = 0;
        for (int dimension = 0; dimension < left.Length; dimension++) sum += left[dimension] * right[dimension];
        return sum;
    }
}
