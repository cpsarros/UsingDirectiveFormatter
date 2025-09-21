using System;
using System.Collections.Generic;
using System.Linq;
using UsingDirectiveFormatter.Contracts;
using UsingDirectiveFormatter.Options;
using UsingDirectiveFormatter.Utilities;

namespace Microsoft.VisualStudio.Text
{
	/// <summary>
	/// TextBufferExtensions
	/// </summary>
	public static class TextBufferExtensions
	{
		/// <summary>
		/// The using namespace directive prefix
		/// </summary>
		private static readonly string UsingNamespaceDirectivePrefix = "using";

		/// <summary>
		/// The namespace declaration prefix
		/// </summary>
		private static readonly string NamespaceDeclarationPrefix = "namespace";

		/// <summary>
		/// Formats the specified buffer.
		/// </summary>
		/// <param name="buffer">The buffer.</param>
		public static void Format(this ITextBuffer buffer, FormatOptionGrid options)
		{
			ArgumentGuard.ArgumentNotNull(buffer, "buffer");
			ArgumentGuard.ArgumentNotNull(options, "options");

			// Parse options
			var sortStandards = new List<SortStandard> { options.SortOrderOption, options.ChainedSortOrderOption };
			var insideNamespaceOption = options.InsideNamespace;
			var sortGroups = options.SortGroups.ToList();

			var snapshot = buffer.CurrentSnapshot;
			if(snapshot.Length == 0) {
				return;
			}

			// State
			int cursor = 0;
			int tail = 0;

			// Preprocessor and comment tracking
			int preprocDepth = 0;
			bool inBlockComment = false;

			// Namespace detection
			bool nsReached = false;
			bool isFileScopedNamespace = false; // "namespace X.Y;"
			bool openedBraceAfterNamespace = false; // traditional "namespace X.Y { ... }"
			int nsInnerInsertPos = -1;

			// Preamble (header comments/whitespace/preprocessor) end position
			int preambleEnd = 0;

			// Using runs (we must support multiple runs, separated by preprocessors)
			int? outerRunStart = null;
			int outerRunEnd = 0;
			var outerRunsToDelete = new List<Span>();
			var outerUsings = new List<string>();

			int? innerRunStart = null;
			int innerRunEnd = 0;
			var innerRunsToDelete = new List<Span>();
			var innerUsings = new List<string>();

			// Indentation to use when inserting inside namespace
			string indent = "";

			// Helper predicates local to method (C# 7.3 supports local functions)
			bool IsPreprocessor(string t)
			{
				return t.StartsWith("#", StringComparison.Ordinal);
			}
			void UpdatePreprocDepth(string t)
			{
				if(t.StartsWith("#if", StringComparison.Ordinal) || t.StartsWith("#region", StringComparison.Ordinal)) {
					preprocDepth++;
				} else if(t.StartsWith("#endif", StringComparison.Ordinal) || t.StartsWith("#endregion", StringComparison.Ordinal)) {
					preprocDepth = Math.Max(0, preprocDepth - 1);
				}
			}
			bool IsLineComment(string trimmed, string full, ref bool blockCommentState)
			{
				if(blockCommentState) {
					if(full.IndexOf("*/", StringComparison.Ordinal) >= 0) {
						blockCommentState = false;
					}
					return true;
				}
				if(trimmed.StartsWith("//", StringComparison.Ordinal)) {
					return true;
				}
				int openIdx = full.IndexOf("/*", StringComparison.Ordinal);
				if(openIdx >= 0) {
					int closeIdx = full.IndexOf("*/", openIdx + 2, StringComparison.Ordinal);
					// If the block comment doesn't close on this line, mark state
					if(closeIdx < 0) {
						blockCommentState = true;
					}
					return true;
				}
				return false;
			}
			void FinalizeOuterRunIfAny()
			{
				if(outerRunStart.HasValue && outerRunEnd > outerRunStart.Value) {
					outerRunsToDelete.Add(new Span(outerRunStart.Value, outerRunEnd - outerRunStart.Value));
				}
				outerRunStart = null;
				outerRunEnd = 0;
			}
			void FinalizeInnerRunIfAny()
			{
				if(innerRunStart.HasValue && innerRunEnd > innerRunStart.Value) {
					innerRunsToDelete.Add(new Span(innerRunStart.Value, innerRunEnd - innerRunStart.Value));
				}
				innerRunStart = null;
				innerRunEnd = 0;
			}

			foreach(var line in snapshot.Lines) {
				var lineText = line.GetText();
				var trimmed = lineText.TrimStart();

				// track absolute positions for this line
				int lineStart = cursor = tail;
				tail += line.LengthIncludingLineBreak;

				// classify line
				bool isPreproc = IsPreprocessor(trimmed);
				if(isPreproc) {
					// A preprocessor line must terminate any open using-run so runs never span across preprocessors
					FinalizeOuterRunIfAny();
					FinalizeInnerRunIfAny();
					UpdatePreprocDepth(trimmed);
				}
				bool isComment = IsLineComment(trimmed, lineText, ref inBlockComment);
				bool isBlank = string.IsNullOrWhiteSpace(trimmed);
				bool isUsing = trimmed.StartsWith(UsingNamespaceDirectivePrefix, StringComparison.Ordinal);

				// preamble detection (header comments/blank/preprocessor) before anything else
				if(!nsReached && !outerRunStart.HasValue) {
					if(isBlank || isComment || isPreproc) {
						preambleEnd = tail;
					}
				}

				// namespace detection
				if(!nsReached && trimmed.StartsWith(NamespaceDeclarationPrefix, StringComparison.Ordinal)) {
					nsReached = true;
					isFileScopedNamespace = trimmed.EndsWith(";", StringComparison.Ordinal);
					openedBraceAfterNamespace = !isFileScopedNamespace && trimmed.IndexOf("{", StringComparison.Ordinal) >= 0;
					if(openedBraceAfterNamespace) {
						// Insert just after the line with the opening brace (includes the newline)
						nsInnerInsertPos = tail;
					}
					// encountering namespace terminates any outer using run
					FinalizeOuterRunIfAny();
				} else if(nsReached && !isFileScopedNamespace && !openedBraceAfterNamespace && trimmed.Equals("{", StringComparison.Ordinal)) {
					openedBraceAfterNamespace = true;
					nsInnerInsertPos = tail;
				}

				// Determine if we're at the very top of the namespace block (before any code)
				bool inNamespaceHead = nsReached && !isFileScopedNamespace && openedBraceAfterNamespace && innerRunStart == null && innerRunEnd == 0 && innerRunsToDelete.Count == 0 && innerUsings.Count == 0;

				// indent discovery for insertion inside namespace
				if(inNamespaceHead && insideNamespaceOption && indent.Length == 0) {
					// First meaningful line (non-empty, non-using, non-preprocessor) gives us indent
					if(!isBlank && !isComment && !isPreproc && !isUsing && !trimmed.Equals("{", StringComparison.Ordinal)) {
						int idx = lineText.IndexOf(trimmed, StringComparison.Ordinal);
						indent = idx > 0 ? lineText.Substring(0, idx) : "";
					}
				}

				// Capture OUTER using run (not inside preprocessor blocks and before namespace)
				if(!nsReached && preprocDepth == 0 && !isPreproc) {
					if(isUsing) {
						if(!outerRunStart.HasValue) {
							outerRunStart = lineStart;
						}
						outerUsings.Add(trimmed.TrimEnd());
						outerRunEnd = tail;
						// continue to next line
						continue;
					} else if(outerRunStart != null) {
						// while in a run, allow comments/blank lines between usings
						if(isBlank || isComment) {
							outerRunEnd = tail;
							continue;
						} else {
							// any other token terminates the run
							FinalizeOuterRunIfAny();
						}
					}
				} else {
					// leaving eligible area terminates the run
					FinalizeOuterRunIfAny();
				}

				// Capture INNER using run (inside namespace header, not inside preprocessor blocks)
				if(inNamespaceHead && preprocDepth == 0 && !isPreproc) {
					if(isUsing) {
						if(!innerRunStart.HasValue) {
							innerRunStart = lineStart;
						}
						innerUsings.Add(trimmed.TrimEnd());
						innerRunEnd = tail;
						continue;
					} else if(innerRunStart != null) {
						if(isBlank || isComment) {
							innerRunEnd = tail;
							continue;
						} else {
							FinalizeInnerRunIfAny();
						}
					}
				} else {
					FinalizeInnerRunIfAny();
				}

				// Stop scanning once we hit first meaningful code line
				bool isSignificantCodeLine =
					!isBlank &&
					!isComment &&
					!isPreproc &&
					!isUsing &&
					!trimmed.Equals("{", StringComparison.Ordinal) &&
					!trimmed.StartsWith(NamespaceDeclarationPrefix, StringComparison.Ordinal);
				if(isSignificantCodeLine) {
					break;
				}
			}

			// finalize any open runs at EOF
			FinalizeOuterRunIfAny();
			FinalizeInnerRunIfAny();

			// Merge the collected using directives (outer + inner) that are not within preprocessor regions
			var allUsings = new List<string>(outerUsings.Count + innerUsings.Count);
			allUsings.AddRange(outerUsings);
			allUsings.AddRange(innerUsings);

			// No eligible using directives found -> nothing to do
			if(!allUsings.Any()) {
				return;
			}

			// Effective destination: do not attempt to put inside for file-scoped namespaces
			bool placeInside = insideNamespaceOption && !isFileScopedNamespace;

			// Determine insertion position
			int insertPos;
			if(placeInside) {
				// Inside traditional namespace
				insertPos = nsInnerInsertPos > -1 ? nsInnerInsertPos : 0;
			} else {
				// Outside: prefer earliest outer-run start, otherwise after preamble
				if(outerRunsToDelete.Count > 0) {
					int minStart = int.MaxValue;
					for(int i = 0; i < outerRunsToDelete.Count; i++) {
						if(outerRunsToDelete[i].Start < minStart) {
							minStart = outerRunsToDelete[i].Start;
						}
					}
					insertPos = minStart;
				} else {
					insertPos = preambleEnd;
				}
			}

			// Sort and group
			var formatted = allUsings
				.Select(s => s.TrimEnd())
				.OrderBySortStandards(new List<SortStandard> { options.SortOrderOption, options.ChainedSortOrderOption })
				.Select(s => (placeInside ? indent : string.Empty) + s)
				.ToList();

			formatted = formatted
				.GroupBySortGroups(sortGroups, options.NewLineBetweenSortGroups)
				.ToList();

			var insertString = string.Join(Environment.NewLine, formatted) + Environment.NewLine;
			if(options.AddEmptyLineAfter) {
				insertString += Environment.NewLine;
			}

			// Apply edits: delete all old runs (including any comments/blank lines between them), then insert the new block.
			var edit = buffer.CreateEdit();

			// Sort delete spans in descending order to avoid shifting indices
			var deleteSpans = new List<Span>();
			deleteSpans.AddRange(innerRunsToDelete);
			deleteSpans.AddRange(outerRunsToDelete);
			if(deleteSpans.Count > 0) {
				deleteSpans.Sort((a, b) => b.Start.CompareTo(a.Start));
				for(int i = 0; i < deleteSpans.Count; i++) {
					edit.Delete(deleteSpans[i]);
				}
			}

			// Insert the newly formatted using directives
			edit.Insert(insertPos, insertString);

			edit.Apply();
		}
	}
}