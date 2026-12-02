namespace Reqnroll.IdeSupport.LSP.Core.Matching;

/// <summary>The span of a single captured parameter within a step's text (character index and length).</summary>
/// <param name="Index">The zero-based character index where the parameter starts within the step text.</param>
/// <param name="Length">The length, in characters, of the parameter's text.</param>
public readonly record struct MatchedStepTextParameter(int Index, int Length);
