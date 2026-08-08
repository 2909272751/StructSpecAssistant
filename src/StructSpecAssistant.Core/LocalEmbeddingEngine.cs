using System.Globalization;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace StructSpecAssistant.Core;

/// <summary>
/// Offline BGE Chinese embedding encoder backed by the bundled ONNX model.
///
/// The encoder is deliberately conservative on Windows: it uses a small fixed batch,
/// a sequential CPU execution session and no native memory arena.  Index construction
/// happens at build time; the desktop application only embeds the user's query.
/// </summary>
public sealed class LocalEmbeddingEngine : IDisposable
{
    public const string DefaultModelId = "BAAI/bge-small-zh-v1.5-onnx-v1";
    public const int Dimensions = 512;
    public const int MaxTokens = 128;
    public const string QueryInstruction = "为这个句子生成表示以用于检索相关文章：";

    // This ONNX export has a Windows-native workspace growth issue for batches > 1.
    // A single-item batch stays stable in a 1,024-iteration stress run, and index
    // construction is an offline operation, so reliability takes precedence here.
    private const int MaximumBatchSize = 1;
    private readonly InferenceSession _session;
    private readonly BertWordPieceTokenizer _tokenizer;
    private readonly int _sequenceLength;

    public LocalEmbeddingEngine(string modelDirectory)
    {
        var modelPath = Path.Combine(modelDirectory, "model.onnx");
        var vocabularyPath = Path.Combine(modelDirectory, "vocab.txt");
        if (!File.Exists(modelPath) || !File.Exists(vocabularyPath))
            throw new FileNotFoundException($"本地 BGE 语义模型不完整：{modelDirectory}");

        var options = new SessionOptions
        {
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_BASIC,
            // The CPU arena reuses the fixed 128-token workspace between calls.  With
            // it disabled, this ONNX export repeatedly allocates native workspaces and
            // exhausts memory during a full-library build.
            EnableCpuMemArena = true,
            IntraOpNumThreads = 1,
            InterOpNumThreads = 1
        };
        _session = new InferenceSession(modelPath, options);
        _tokenizer = new BertWordPieceTokenizer(vocabularyPath);
        _sequenceLength = ResolveSequenceLength(_session);
    }

    public int SequenceLength => _sequenceLength;

    public float[] EmbedQuery(string text) => Embed(QueryInstruction + text);

    public float[] EmbedDocument(string text) => Embed(text);

    public float[] Embed(string text) => EmbedBatch([text])[0];

    public IReadOnlyList<float[]> EmbedDocuments(IReadOnlyList<string> texts) => EmbedBatch(texts);

    private IReadOnlyList<float[]> EmbedBatch(IReadOnlyList<string> texts)
    {
        if (texts.Count == 0) return [];
        var vectors = new List<float[]>(texts.Count);
        for (var start = 0; start < texts.Count; start += MaximumBatchSize)
        {
            var batch = texts.Skip(start).Take(MaximumBatchSize).ToList();
            vectors.AddRange(RunBatch(batch));
        }
        return vectors;
    }

    private IReadOnlyList<float[]> RunBatch(IReadOnlyList<string> batch)
    {
        var inputIds = new DenseTensor<long>(new[] { batch.Count, _sequenceLength });
        var attentionMask = new DenseTensor<long>(new[] { batch.Count, _sequenceLength });
        var tokenTypeIds = new DenseTensor<long>(new[] { batch.Count, _sequenceLength });
        for (var row = 0; row < batch.Count; row++)
        {
            var encoded = _tokenizer.Encode(batch[row] ?? string.Empty, _sequenceLength);
            var count = Math.Min(_sequenceLength, encoded.InputIds.Length);
            for (var column = 0; column < count; column++)
            {
                inputIds[row, column] = encoded.InputIds[column];
                attentionMask[row, column] = encoded.AttentionMask[column];
                tokenTypeIds[row, column] = encoded.TokenTypeIds[column];
            }
        }

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
            NamedOnnxValue.CreateFromTensor("attention_mask", attentionMask)
        };
        if (_session.InputMetadata.ContainsKey("token_type_ids"))
            inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", tokenTypeIds));

        using var outputs = _session.Run(inputs);
        var output = outputs.FirstOrDefault(item => item.Name == "embedding")
                     ?? outputs.First();
        var tensor = output.AsTensor<float>();
        if (tensor.Dimensions.Length != 2 || tensor.Dimensions[0] != batch.Count ||
            tensor.Dimensions[1] != Dimensions)
            throw new InvalidDataException(
                $"BGE 输出维度异常：[{string.Join(',', tensor.Dimensions.ToArray())}]，预期 [{batch.Count},{Dimensions}]");

        var result = new List<float[]>(batch.Count);
        for (var row = 0; row < batch.Count; row++)
        {
            var vector = new float[Dimensions];
            var normSquared = 0f;
            for (var column = 0; column < Dimensions; column++)
            {
                var value = tensor[row, column];
                if (float.IsNaN(value) || float.IsInfinity(value))
                    throw new InvalidDataException("BGE 输出包含无效数值。");
                vector[column] = value;
                normSquared += value * value;
            }
            var norm = MathF.Sqrt(normSquared);
            if (norm <= 0) throw new InvalidDataException("BGE 输出为零向量。");
            for (var column = 0; column < Dimensions; column++) vector[column] /= norm;
            result.Add(vector);
        }
        return result;
    }

    private static int ResolveSequenceLength(InferenceSession session)
    {
        if (!session.InputMetadata.TryGetValue("input_ids", out var metadata) ||
            metadata.Dimensions.Length != 2)
            throw new InvalidDataException("BGE ONNX 模型缺少二维 input_ids 输入。");
        var declared = metadata.Dimensions[1];
        return declared is > 0 and <= MaxTokens ? declared : MaxTokens;
    }

    public void Dispose() => _session.Dispose();
}

internal sealed class BertWordPieceTokenizer
{
    private readonly Dictionary<string, long> _vocabulary;
    private readonly long _unknown;
    private readonly long _classification;
    private readonly long _separator;

    public BertWordPieceTokenizer(string vocabularyPath)
    {
        _vocabulary = File.ReadLines(vocabularyPath, Encoding.UTF8)
            .Select((token, index) => (token, index))
            .ToDictionary(item => item.token, item => (long)item.index, StringComparer.Ordinal);
        _unknown = Required("[UNK]");
        _classification = Required("[CLS]");
        _separator = Required("[SEP]");
    }

    public TokenizedInput Encode(string text, int maximumTokens)
    {
        var ids = new List<long>(Math.Min(maximumTokens, text.Length + 2)) { _classification };
        foreach (var token in BasicTokenize(text))
        {
            foreach (var id in WordPiece(token))
            {
                if (ids.Count >= maximumTokens - 1) break;
                ids.Add(id);
            }
            if (ids.Count >= maximumTokens - 1) break;
        }
        ids.Add(_separator);
        return new TokenizedInput(ids.ToArray(), Enumerable.Repeat(1L, ids.Count).ToArray(), new long[ids.Count]);
    }

    private long Required(string token) =>
        _vocabulary.TryGetValue(token, out var id) ? id : throw new InvalidDataException($"词表缺少 {token}");

    private IEnumerable<long> WordPiece(string token)
    {
        if (_vocabulary.TryGetValue(token, out var direct))
        {
            yield return direct;
            yield break;
        }
        if (token.Length > 100)
        {
            yield return _unknown;
            yield break;
        }
        var start = 0;
        var pieces = new List<long>();
        while (start < token.Length)
        {
            var end = token.Length;
            long found = -1;
            while (start < end)
            {
                var piece = token[start..end];
                if (start > 0) piece = "##" + piece;
                if (_vocabulary.TryGetValue(piece, out found)) break;
                end--;
            }
            if (found < 0)
            {
                yield return _unknown;
                yield break;
            }
            pieces.Add(found);
            start = end;
        }
        foreach (var piece in pieces) yield return piece;
    }

    private static IEnumerable<string> BasicTokenize(string text)
    {
        var current = new StringBuilder();
        foreach (var rune in text.Normalize(NormalizationForm.FormC).EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (Rune.IsWhiteSpace(rune) || category is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                if (current.Length > 0) { yield return current.ToString(); current.Clear(); }
                continue;
            }
            if (IsCjk(rune.Value) || IsPunctuation(category))
            {
                if (current.Length > 0) { yield return current.ToString(); current.Clear(); }
                yield return rune.ToString().ToLowerInvariant();
                continue;
            }
            current.Append(rune.ToString().ToLowerInvariant());
        }
        if (current.Length > 0) yield return current.ToString();
    }

    private static bool IsPunctuation(UnicodeCategory category) => category is
        UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation or
        UnicodeCategory.OpenPunctuation or UnicodeCategory.ClosePunctuation or
        UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation or
        UnicodeCategory.OtherPunctuation;

    private static bool IsCjk(int value) =>
        value is >= 0x4E00 and <= 0x9FFF or
        >= 0x3400 and <= 0x4DBF or
        >= 0x20000 and <= 0x2FA1F;
}

internal sealed record TokenizedInput(long[] InputIds, long[] AttentionMask, long[] TokenTypeIds);
