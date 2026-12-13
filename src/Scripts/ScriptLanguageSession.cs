using System.Collections.Immutable;
using System.Text;
using Mendako.DTOs;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Completion;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.QuickInfo;
using Microsoft.CodeAnalysis.Tags;
using Microsoft.CodeAnalysis.Text;

namespace Mendako.Scripts
{
    public sealed class ScriptLanguageSession : IDisposable
    {
        private const string ScriptFileName = "Script.cs";

        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly AdhocWorkspace _workspace;
        private DocumentId _scriptDocId;

        public ScriptLanguageSession(MefHostServices hostServices, IReadOnlyList<MetadataReference> references)
        {
            _workspace = new AdhocWorkspace(hostServices);

            var project = _workspace.AddProject(
                ProjectInfo.Create(
                    ProjectId.CreateNewId(),
                    VersionStamp.Create(),
                    "MendakoScriptEditor",
                    "MendakoScriptEditor",
                    LanguageNames.CSharp)
                .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .WithParseOptions(new CSharpParseOptions(LanguageVersion.Latest))
                .WithMetadataReferences(references));

            var solution = _workspace.CurrentSolution
                .AddDocument(DocumentId.CreateNewId(project.Id), "GlobalUsings.g.cs", SourceText.From(ScriptCompiler.GlobalUsings));

            _scriptDocId = DocumentId.CreateNewId(project.Id);
            solution = solution.AddDocument(_scriptDocId, ScriptFileName, SourceText.From(string.Empty));
            _workspace.TryApplyChanges(solution);
        }

        public async Task UpdateCodeAsync(string code, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ApplyCodeCore(code);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<IReadOnlyList<ScriptDiagnosticDto>> GetDiagnosticsAsync(
            string? code,
            CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (code is not null)
                {
                    ApplyCodeCore(code);
                }

                var doc = GetScriptDocument();
                var model = await doc.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
                if (model is null)
                {
                    return [];
                }

                return model.GetDiagnostics(cancellationToken: cancellationToken)
                    .Where(d => d.Severity != DiagnosticSeverity.Hidden && d.Location.IsInSource)
                    .Select(MapDiagnostic)
                    .ToList();
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<IReadOnlyList<ScriptCompletionItemDto>> GetCompletionsAsync(
            string? code,
            int line,
            int column,
            string? triggerChar,
            CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (code is not null)
                {
                    ApplyCodeCore(code);
                }

                var doc = GetScriptDocument();
                var text = await doc.GetTextAsync(cancellationToken).ConfigureAwait(false);
                var position = GetOffset(text, line, column);
                var service = CompletionService.GetService(doc);
                if (service is null)
                {
                    return [];
                }

                var trigger = !string.IsNullOrEmpty(triggerChar)
                    ? CompletionTrigger.CreateInsertionTrigger(triggerChar[0])
                    : CompletionTrigger.Invoke;

                var list = await service.GetCompletionsAsync(doc, position, trigger, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (list is null || list.ItemsList.Count == 0)
                {
                    return [];
                }

                var prefix = ExtractIdentifierPrefix(text, position);
                var items = FilterAndRankCompletions(list.ItemsList, prefix);

                return items
                    .Take(200)
                    .Select(MapCompletionItem)
                    .ToList();
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<ScriptHoverDto?> GetHoverAsync(
            string? code,
            int line,
            int column,
            CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (code is not null)
                {
                    ApplyCodeCore(code);
                }

                var doc = GetScriptDocument();
                var text = await doc.GetTextAsync(cancellationToken).ConfigureAwait(false);
                var position = GetOffset(text, line, column);
                var service = QuickInfoService.GetService(doc);
                if (service is null)
                {
                    return null;
                }

                var info = await service.GetQuickInfoAsync(doc, position, cancellationToken).ConfigureAwait(false);
                if (info is null || info.Sections.Length == 0)
                {
                    return null;
                }

                var lineSpan = text.Lines.GetLinePositionSpan(info.Span);
                var markdown = FormatQuickInfo(info);
                if (string.IsNullOrWhiteSpace(markdown))
                {
                    return null;
                }

                return new ScriptHoverDto(
                    markdown,
                    lineSpan.Start.Line + 1,
                    lineSpan.Start.Character + 1,
                    lineSpan.End.Line + 1,
                    lineSpan.End.Character + 1);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<ScriptDefinitionDto?> GetDefinitionAsync(
            string? code,
            int line,
            int column,
            CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (code is not null)
                {
                    ApplyCodeCore(code);
                }

                var doc = GetScriptDocument();
                var text = await doc.GetTextAsync(cancellationToken).ConfigureAwait(false);
                var model = await doc.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
                if (model is null)
                {
                    return null;
                }

                var position = GetOffset(text, line, column);
                var symbol = await SymbolFinder.FindSymbolAtPositionAsync(model, position, _workspace, cancellationToken)
                    .ConfigureAwait(false);
                if (symbol is null)
                {
                    return null;
                }

                var sourceLoc = symbol.Locations.FirstOrDefault(loc =>
                    loc.IsInSource && string.Equals(loc.SourceTree?.FilePath, ScriptFileName, StringComparison.Ordinal));
                if (sourceLoc is not null)
                {
                    var span = sourceLoc.GetLineSpan();
                    return new ScriptDefinitionDto(
                        "source",
                        span.StartLinePosition.Line + 1,
                        span.StartLinePosition.Character + 1,
                        span.EndLinePosition.Line + 1,
                        span.EndLinePosition.Character + 1);
                }

                return new ScriptDefinitionDto(
                    "metadata",
                    1,
                    1,
                    1,
                    1,
                    SymbolName: symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    PreviewCode: BuildMetadataPreview(symbol));
            }
            finally
            {
                _gate.Release();
            }
        }

        public void Dispose()
        {
            _workspace.Dispose();
            _gate.Dispose();
        }

        private void ApplyCodeCore(string code)
        {
            var next = _workspace.CurrentSolution.WithDocumentText(_scriptDocId, SourceText.From(code));
            _workspace.TryApplyChanges(next);
        }

        private Document GetScriptDocument()
        {
            return _workspace.CurrentSolution.GetDocument(_scriptDocId)
                ?? throw new InvalidOperationException("Editor document is missing from workspace.");
        }

        private static int GetOffset(SourceText text, int line, int column)
        {
            var lineIndex = Math.Clamp(line - 1, 0, Math.Max(0, text.Lines.Count - 1));
            var textLine = text.Lines[lineIndex];
            var colOffset = Math.Clamp(column - 1, 0, textLine.Span.Length);
            return textLine.Start + colOffset;
        }

        private static string ExtractIdentifierPrefix(SourceText text, int position)
        {
            var idx = position - 1;
            while (idx >= 0)
            {
                var ch = text[idx];
                if (char.IsLetterOrDigit(ch) || ch == '_')
                {
                    idx--;
                }
                else
                {
                    break;
                }
            }

            var start = idx + 1;
            return start < position
                ? text.ToString(TextSpan.FromBounds(start, position))
                : string.Empty;
        }

        private static IEnumerable<CompletionItem> FilterAndRankCompletions(
            IReadOnlyList<CompletionItem> items,
            string prefix)
        {
            if (string.IsNullOrEmpty(prefix))
            {
                return items.OrderBy(i => GetTagPriority(i.Tags)).ThenBy(i => i.SortText, StringComparer.OrdinalIgnoreCase);
            }

            return items
                .Where(i =>
                    i.FilterText.Contains(prefix, StringComparison.OrdinalIgnoreCase)
                    || i.DisplayText.Contains(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(i => i.FilterText.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(i => GetTagPriority(i.Tags))
                .ThenBy(i => i.SortText, StringComparer.OrdinalIgnoreCase);
        }

        private static int GetTagPriority(ImmutableArray<string> tags)
        {
            foreach (var tag in tags)
            {
                if (tag is WellKnownTags.Local or WellKnownTags.Parameter)
                {
                    return 0;
                }

                if (tag is WellKnownTags.Property or WellKnownTags.Method or WellKnownTags.Field)
                {
                    return 1;
                }

                if (tag is WellKnownTags.Keyword)
                {
                    return 2;
                }
            }

            return 3;
        }

        private static ScriptDiagnosticDto MapDiagnostic(Diagnostic diagnostic)
        {
            var span = diagnostic.Location.GetLineSpan();
            var severity = diagnostic.Severity switch
            {
                DiagnosticSeverity.Error => "error",
                DiagnosticSeverity.Warning => "warning",
                _ => "info",
            };

            return new ScriptDiagnosticDto(
                span.StartLinePosition.Line + 1,
                span.StartLinePosition.Character + 1,
                span.EndLinePosition.Line + 1,
                span.EndLinePosition.Character + 1,
                severity,
                diagnostic.Id,
                diagnostic.GetMessage());
        }

        private static ScriptCompletionItemDto MapCompletionItem(CompletionItem item)
        {
            var kind = ResolveCompletionKind(item.Tags);
            return new ScriptCompletionItemDto(
                item.DisplayText,
                kind,
                item.DisplayText,
                string.IsNullOrEmpty(item.InlineDescription) ? null : item.InlineDescription,
                item.SortText,
                item.FilterText);
        }

        private static string ResolveCompletionKind(ImmutableArray<string> tags)
        {
            foreach (var tag in tags)
            {
                var mapped = tag switch
                {
                    WellKnownTags.Method or WellKnownTags.ExtensionMethod => "Method",
                    WellKnownTags.Property => "Property",
                    WellKnownTags.Field => "Field",
                    WellKnownTags.Class => "Class",
                    WellKnownTags.Interface => "Interface",
                    WellKnownTags.Structure => "Struct",
                    WellKnownTags.Enum => "Enum",
                    WellKnownTags.EnumMember => "EnumMember",
                    WellKnownTags.Keyword => "Keyword",
                    WellKnownTags.Local or WellKnownTags.Parameter => "Variable",
                    WellKnownTags.Namespace => "Module",
                    WellKnownTags.Constant => "Constant",
                    WellKnownTags.Event => "Event",
                    WellKnownTags.Delegate => "Function",
                    WellKnownTags.Snippet => "Snippet",
                    _ => null,
                };
                if (mapped is not null)
                {
                    return mapped;
                }
            }

            return "Text";
        }

        private static string FormatQuickInfo(QuickInfoItem info)
        {
            var sb = new StringBuilder();
            foreach (var section in info.Sections)
            {
                if (string.IsNullOrWhiteSpace(section.Text))
                {
                    continue;
                }

                if (string.Equals(section.Kind, QuickInfoSectionKinds.Description, StringComparison.Ordinal))
                {
                    sb.AppendLine("```csharp");
                    sb.AppendLine(section.Text.Trim());
                    sb.AppendLine("```");
                }
                else
                {
                    sb.AppendLine();
                    sb.AppendLine(section.Text.Trim());
                }
            }

            return sb.ToString().Trim();
        }

        private static string BuildMetadataPreview(ISymbol symbol)
        {
            var targetType = symbol as INamedTypeSymbol ?? symbol.ContainingType;
            if (targetType is null)
            {
                return $"// Metadata symbol\n{symbol.ToDisplayString()}";
            }

            var sb = new StringBuilder();
            sb.AppendLine($"// Assembly: {targetType.ContainingAssembly?.Name ?? "unknown"}");
            if (!targetType.ContainingNamespace.IsGlobalNamespace)
            {
                sb.AppendLine($"namespace {targetType.ContainingNamespace.ToDisplayString()};");
                sb.AppendLine();
            }

            sb.AppendLine(targetType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat
                .WithMemberOptions(SymbolDisplayMemberOptions.IncludeAccessibility | SymbolDisplayMemberOptions.IncludeModifiers)));
            sb.AppendLine("{");

            foreach (var member in targetType.GetMembers()
                .Where(m => m.DeclaredAccessibility == Accessibility.Public && !m.IsImplicitlyDeclared)
                .Take(40))
            {
                if (member is IMethodSymbol method && method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet)
                {
                    continue;
                }

                sb.Append("    ");
                sb.Append(member.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat
                    .WithMemberOptions(
                        SymbolDisplayMemberOptions.IncludeAccessibility |
                        SymbolDisplayMemberOptions.IncludeType |
                        SymbolDisplayMemberOptions.IncludeParameters |
                        SymbolDisplayMemberOptions.IncludeModifiers)));
                sb.AppendLine(";");
            }

            sb.AppendLine("}");
            return sb.ToString();
        }
    }
}
