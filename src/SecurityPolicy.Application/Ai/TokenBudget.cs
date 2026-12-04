using System.Text;
using SecurityPolicy.Application.Processing;

namespace SecurityPolicy.Application.Ai;

/// <summary>
/// Model-aware token limits for the AI paths. The Phase 3 estimate (shown in the UI) is unchanged; here, limits are
/// enforced with bounds that hold for the actual tokenizer families, and the provider-reported counts are recorded.
/// </summary>
public static class TokenBudget
{
    /// <summary>
    /// Upper bound of SentencePiece tokens (BGE-M3 / XLM-RoBERTa) for a text: the tokenizer applies NFKC and every
    /// token covers at least one normalized character (unknown characters become one &lt;unk&gt; token), plus the two
    /// special tokens. So an input whose bound is within the model limit can never be truncated.
    /// </summary>
    public static int SentencePieceUpperBound(string text) => text.Normalize(NormalizationForm.FormKC).Length + 2;

    /// <summary>
    /// Planning estimate for generation prompts (byte-level BPE models such as Qwen and Gemma): the Phase 3 estimate
    /// with a 30 % safety margin. Overflow is still detected afterwards from the provider-reported prompt tokens.
    /// </summary>
    public static int GenerationEstimate(string text) => (int)Math.Ceiling(TokenEstimator.Estimate(text) * 1.3);
}
