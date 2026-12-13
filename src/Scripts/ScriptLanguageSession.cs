using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Mendako.DTOs;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Classification;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.Completion;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.QuickInfo;
using Microsoft.CodeAnalysis.Rename;
using Microsoft.CodeAnalysis.Tags;
using Microsoft.CodeAnalysis.Text;

namespace Mendako.Scripts
{
    public sealed class ScriptLanguageSession : IDisposable
    {
        private const string ScriptFileName = "Script.cs";

        public static readonly IReadOnlyList<string> SemanticTokenLegend =
        [
            "namespace",
            "class",
            "struct",
            "interface",
            "enum",
            "delegate",
            "typeParameter",
            "method",
            "property",
            "field",
            "enumMember",
            "event",
            "parameter",
            "variable",
            "constant",
            "controlKeyword",
            "keyword",
            "operator",
            "string",
            "stringEscape",
            "number",
            "comment",
            "preprocessor",
        ];

        private static readonly IReadOnlyDictionary<string, int> ClassificationToTokenType =
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                [ClassificationTypeNames.NamespaceName] = 0,
                [ClassificationTypeNames.ClassName] = 1,
                [ClassificationTypeNames.RecordClassName] = 1,
                [ClassificationTypeNames.StructName] = 2,
                [ClassificationTypeNames.RecordStructName] = 2,
                [ClassificationTypeNames.InterfaceName] = 3,
                [ClassificationTypeNames.EnumName] = 4,
                [ClassificationTypeNames.DelegateName] = 5,
                [ClassificationTypeNames.TypeParameterName] = 6,
                [ClassificationTypeNames.MethodName] = 7,
                [ClassificationTypeNames.ExtensionMethodName] = 7,
                [ClassificationTypeNames.PropertyName] = 8,
                [ClassificationTypeNames.FieldName] = 9,
                [ClassificationTypeNames.EnumMemberName] = 10,
                [ClassificationTypeNames.EventName] = 11,
                [ClassificationTypeNames.ParameterName] = 12,
                [ClassificationTypeNames.LocalName] = 13,
                [ClassificationTypeNames.ConstantName] = 14,
                [ClassificationTypeNames.ControlKeyword] = 15,
                [ClassificationTypeNames.Keyword] = 16,
                [ClassificationTypeNames.Operator] = 17,
                [ClassificationTypeNames.OperatorOverloaded] = 17,
                [ClassificationTypeNames.StringLiteral] = 18,
                [ClassificationTypeNames.VerbatimStringLiteral] = 18,
                [ClassificationTypeNames.StringEscapeCharacter] = 19,
                [ClassificationTypeNames.NumericLiteral] = 20,
                [ClassificationTypeNames.Comment] = 21,
                [ClassificationTypeNames.XmlDocCommentText] = 21,
                [ClassificationTypeNames.XmlDocCommentDelimiter] = 21,
                [ClassificationTypeNames.XmlDocCommentName] = 21,
                [ClassificationTypeNames.XmlDocCommentAttributeName] = 21,
                [ClassificationTypeNames.XmlDocCommentAttributeQuotes] = 21,
                [ClassificationTypeNames.XmlDocCommentAttributeValue] = 21,
                [ClassificationTypeNames.PreprocessorKeyword] = 22,
            };

        private static readonly SymbolDisplayFormat SignatureDisplayFormat = new(
            globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
            memberOptions:
                SymbolDisplayMemberOptions.IncludeParameters |
                SymbolDisplayMemberOptions.IncludeType |
                SymbolDisplayMemberOptions.IncludeContainingType,
            parameterOptions:
                SymbolDisplayParameterOptions.IncludeType |
                SymbolDisplayParameterOptions.IncludeName |
                SymbolDisplayParameterOptions.IncludeDefaultValue |
                SymbolDisplayParameterOptions.IncludeParamsRefOut,
            miscellaneousOptions:
                SymbolDisplayMiscellaneousOptions.UseSpecialTypes |
                SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

        private static readonly SymbolDisplayFormat ParameterDisplayFormat = new(
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
            parameterOptions:
                SymbolDisplayParameterOptions.IncludeType |
                SymbolDisplayParameterOptions.IncludeName |
                SymbolDisplayParameterOptions.IncludeDefaultValue |
                SymbolDisplayParameterOptions.IncludeParamsRefOut,
            miscellaneousOptions:
                SymbolDisplayMiscellaneousOptions.UseSpecialTypes |
                SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly AdhocWorkspace _workspace;
        private readonly DocumentId _scriptDocId;
        private readonly IReadOnlyDictionary<string, IReadOnlyList<CodeFixProvider>> _codeFixersByDiagnostic;
        private readonly IReadOnlyList<CodeRefactoringProvider> _refactorings;

        private string? _lastCode;
        private long _completionGeneration;
        private (long Generation, Document Document, IReadOnlyList<CompletionItem> Items)? _lastCompletionSnapshot;

        public ScriptLanguageSession(MefHostServices hostServices, IReadOnlyList<MetadataReference> references)
            : this(
                hostServices,
                references,
                new Dictionary<string, IReadOnlyList<CodeFixProvider>>(StringComparer.OrdinalIgnoreCase),
                [])
        {
        }

        public ScriptLanguageSession(
            MefHostServices hostServices,
            IReadOnlyList<MetadataReference> references,
            IReadOnlyDictionary<string, IReadOnlyList<CodeFixProvider>> codeFixersByDiagnostic,
            IReadOnlyList<CodeRefactoringProvider> refactorings)
        {
            _codeFixersByDiagnostic = codeFixersByDiagnostic;
            _refactorings = refactorings;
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
            _lastCode = string.Empty;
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

        public async Task<ScriptSemanticTokensDto> GetSemanticTokensAsync(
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
                var text = await doc.GetTextAsync(cancellationToken).ConfigureAwait(false);
                if (text.Length == 0)
                {
                    return new ScriptSemanticTokensDto([]);
                }

                var classified = await Classifier.GetClassifiedSpansAsync(
                    doc,
                    new TextSpan(0, text.Length),
                    cancellationToken).ConfigureAwait(false);

                return BuildSemanticTokens(text, classified);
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
                var filtered = FilterAndRankCompletions(list.ItemsList, prefix)
                    .Take(250)
                    .ToList();

                var generation = Interlocked.Increment(ref _completionGeneration);
                _lastCompletionSnapshot = (generation, doc, filtered);

                var result = new List<ScriptCompletionItemDto>(filtered.Count);
                for (var i = 0; i < filtered.Count; i++)
                {
                    result.Add(MapCompletionItem(filtered[i], $"{generation}:{i}"));
                }

                return result;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<ScriptCompletionItemDto?> ResolveCompletionAsync(
            string itemId,
            CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (string.IsNullOrWhiteSpace(itemId) || _lastCompletionSnapshot is not { } snapshot)
                {
                    return null;
                }

                var parts = itemId.Split(':', 2);
                if (parts.Length != 2
                    || !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var generation)
                    || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index)
                    || generation != snapshot.Generation
                    || index < 0
                    || index >= snapshot.Items.Count)
                {
                    return null;
                }

                var item = snapshot.Items[index];
                var service = CompletionService.GetService(snapshot.Document);
                if (service is null)
                {
                    return null;
                }

                var desc = await service.GetDescriptionAsync(snapshot.Document, item, cancellationToken)
                    .ConfigureAwait(false);
                if (desc is null || desc.TaggedParts.IsDefaultOrEmpty)
                {
                    return MapCompletionItem(item, itemId);
                }

                var detail = string.Concat(desc.TaggedParts.Select(p => p.Text)).Trim();
                return new ScriptCompletionItemDto(
                    Label: FormatCompletionLabel(item),
                    Kind: ResolveCompletionKind(item.Tags),
                    InsertText: item.DisplayText,
                    Detail: string.IsNullOrWhiteSpace(detail) ? null : detail,
                    SortText: item.SortText,
                    FilterText: item.FilterText,
                    Documentation: null,
                    ItemId: itemId);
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

        public async Task<ScriptSignatureHelpDto?> GetSignatureHelpAsync(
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
                var root = await doc.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
                var model = await doc.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
                if (root is null || model is null)
                {
                    return null;
                }

                var position = GetOffset(text, line, column);
                return BuildSignatureHelp(root, model, position, cancellationToken);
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

        public async Task<IReadOnlyList<ScriptCodeActionDto>> GetCodeActionsAsync(
            string? code,
            int startLine,
            int startColumn,
            int endLine,
            int endColumn,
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
                    return [];
                }

                var startOffset = GetOffset(text, startLine, startColumn);
                var endOffset = Math.Max(startOffset, GetOffset(text, endLine, endColumn));
                var selectionSpan = TextSpan.FromBounds(startOffset, endOffset);
                var selectionLines = text.Lines.GetLinePositionSpan(selectionSpan);

                var collected = new List<(CodeAction Action, string Kind, string? DiagnosticCode)>();
                await CollectCodeFixesAsync(doc, model, selectionSpan, selectionLines, collected, cancellationToken)
                    .ConfigureAwait(false);
                await CollectRefactoringsAsync(doc, selectionSpan, collected, cancellationToken)
                    .ConfigureAwait(false);

                var result = new List<ScriptCodeActionDto>();
                var seenTitles = new HashSet<string>(StringComparer.Ordinal);

                foreach (var (action, kind, diagCode) in collected)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!seenTitles.Add($"{kind}:{action.Title}"))
                    {
                        continue;
                    }

                    var edits = await MaterializeCodeActionEditsAsync(doc, text, action, cancellationToken)
                        .ConfigureAwait(false);
                    if (edits.Count == 0)
                    {
                        continue;
                    }

                    result.Add(new ScriptCodeActionDto(
                        Title: action.Title,
                        Kind: kind,
                        IsPreferred: string.Equals(kind, "quickfix", StringComparison.Ordinal) && result.Count == 0,
                        DiagnosticCode: diagCode,
                        Edits: edits));

                    if (result.Count >= 20)
                    {
                        break;
                    }
                }

                return result;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<IReadOnlyList<ScriptTextEditDto>> FormatDocumentAsync(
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
                var text = await doc.GetTextAsync(cancellationToken).ConfigureAwait(false);
                var formattedDoc = await Formatter.FormatAsync(doc, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                return await BuildTextEditsAsync(doc, text, formattedDoc, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<IReadOnlyList<ScriptTextEditDto>> GetRenameEditsAsync(
            string? code,
            int line,
            int column,
            string newName,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(newName) || !SyntaxFacts.IsValidIdentifier(newName))
            {
                throw new InvalidOperationException($"'{newName}' is not a valid C# identifier.");
            }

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
                    return [];
                }

                var position = GetOffset(text, line, column);
                var symbol = await SymbolFinder.FindSymbolAtPositionAsync(model, position, _workspace, cancellationToken)
                    .ConfigureAwait(false);
                if (symbol is null)
                {
                    return [];
                }

                var isLocalSourceSymbol = symbol.Locations.Any(loc =>
                    loc.IsInSource && string.Equals(loc.SourceTree?.FilePath, ScriptFileName, StringComparison.Ordinal));
                if (!isLocalSourceSymbol)
                {
                    throw new InvalidOperationException($"Cannot rename metadata symbol '{symbol.Name}'.");
                }

                var renamedSolution = await Renamer.RenameSymbolAsync(
                    _workspace.CurrentSolution,
                    symbol,
                    new SymbolRenameOptions(),
                    newName,
                    cancellationToken).ConfigureAwait(false);

                var renamedDoc = renamedSolution.GetDocument(_scriptDocId);
                if (renamedDoc is null)
                {
                    return [];
                }

                return await BuildTextEditsAsync(doc, text, renamedDoc, cancellationToken).ConfigureAwait(false);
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
            if (string.Equals(code, _lastCode, StringComparison.Ordinal))
            {
                return;
            }

            var next = _workspace.CurrentSolution.WithDocumentText(_scriptDocId, SourceText.From(code));
            _workspace.TryApplyChanges(next);
            _lastCode = code;
        }

        private Document GetScriptDocument()
        {
            return _workspace.CurrentSolution.GetDocument(_scriptDocId)
                ?? throw new InvalidOperationException("Editor document is missing from workspace.");
        }

        private static ScriptSemanticTokensDto BuildSemanticTokens(
            SourceText text,
            IEnumerable<ClassifiedSpan> spans)
        {
            var grouped = spans
                .Where(s => s.TextSpan.Length > 0)
                .OrderBy(s => s.TextSpan.Start)
                .ThenBy(s => s.TextSpan.Length)
                .ToList();

            var data = new List<int>(grouped.Count * 2);
            var prevLine = 0;
            var prevCol = 0;
            var lastEnd = 0;

            var idx = 0;
            while (idx < grouped.Count)
            {
                var currentSpan = grouped[idx].TextSpan;
                var tokenType = -1;
                var modifiers = 0;

                while (idx < grouped.Count && grouped[idx].TextSpan == currentSpan)
                {
                    var ct = grouped[idx].ClassificationType;
                    if (ClassificationToTokenType.TryGetValue(ct, out var mappedType))
                    {
                        tokenType = mappedType;
                    }
                    else if (string.Equals(ct, ClassificationTypeNames.StaticSymbol, StringComparison.Ordinal))
                    {
                        modifiers |= 1;
                    }
                    idx++;
                }

                if (tokenType < 0 || currentSpan.Start < lastEnd)
                {
                    continue;
                }

                var linePos = text.Lines.GetLinePositionSpan(currentSpan);
                if (linePos.Start.Line != linePos.End.Line)
                {
                    continue;
                }

                var tokenLine = linePos.Start.Line;
                var tokenCol = linePos.Start.Character;
                var length = currentSpan.Length;
                if (length <= 0)
                {
                    continue;
                }

                var deltaLine = tokenLine - prevLine;
                var deltaStart = deltaLine == 0 ? tokenCol - prevCol : tokenCol;

                data.Add(deltaLine);
                data.Add(deltaStart);
                data.Add(length);
                data.Add(tokenType);
                data.Add(modifiers);

                prevLine = tokenLine;
                prevCol = tokenCol;
                lastEnd = currentSpan.End;
            }

            return new ScriptSemanticTokensDto(data);
        }

        private static ScriptSignatureHelpDto? BuildSignatureHelp(
            SyntaxNode root,
            SemanticModel model,
            int position,
            CancellationToken cancellationToken)
        {
            var lookupPos = Math.Clamp(position - 1, 0, Math.Max(0, root.FullSpan.End - 1));
            var token = root.FindToken(lookupPos);
            var argList = token.Parent?.AncestorsAndSelf().OfType<ArgumentListSyntax>().FirstOrDefault(a =>
                a.OpenParenToken.Span.End <= position
                && (a.CloseParenToken.IsMissing || a.CloseParenToken.SpanStart >= position));

            if (argList is null)
            {
                return null;
            }

            var activeParam = CountActiveParameter(argList, position);
            var (methods, resolvedMethod) = ResolveSignatureCandidates(argList, model, cancellationToken);
            if (methods.Count == 0)
            {
                return null;
            }

            return FormatSignatureHelp(methods, resolvedMethod, activeParam);
        }

        private static int CountActiveParameter(ArgumentListSyntax argList, int position)
        {
            var activeParam = 0;
            foreach (var item in argList.Arguments.GetWithSeparators())
            {
                if (item.IsToken && item.Span.End <= position)
                {
                    activeParam++;
                }
            }

            return activeParam;
        }

        private static (List<IMethodSymbol> Methods, IMethodSymbol? ResolvedMethod) ResolveSignatureCandidates(
            ArgumentListSyntax argList,
            SemanticModel model,
            CancellationToken cancellationToken)
        {
            var methods = new List<IMethodSymbol>();
            IMethodSymbol? resolvedMethod = null;

            switch (argList.Parent)
            {
                case InvocationExpressionSyntax invocation:
                    resolvedMethod = model.GetSymbolInfo(invocation, cancellationToken).Symbol as IMethodSymbol;
                    methods.AddRange(model.GetMemberGroup(invocation.Expression, cancellationToken).OfType<IMethodSymbol>());
                    break;

                case BaseObjectCreationExpressionSyntax objCreation:
                    resolvedMethod = model.GetSymbolInfo(objCreation, cancellationToken).Symbol as IMethodSymbol;
                    var type = model.GetTypeInfo(objCreation, cancellationToken).Type;
                    if (type is not null)
                    {
                        methods.AddRange(type.GetMembers(WellKnownMemberNames.InstanceConstructorName).OfType<IMethodSymbol>());
                    }
                    break;
            }

            if (methods.Count == 0 && resolvedMethod is not null)
            {
                methods.Add(resolvedMethod);
            }

            return (methods, resolvedMethod);
        }

        private static ScriptSignatureHelpDto FormatSignatureHelp(
            List<IMethodSymbol> methods,
            IMethodSymbol? resolvedMethod,
            int activeParam)
        {
            var ordered = methods
                .Distinct(SymbolEqualityComparer.Default)
                .OfType<IMethodSymbol>()
                .OrderBy(m => m.Parameters.Length)
                .ToList();

            var signatures = new List<ScriptSignatureInformationDto>(ordered.Count);
            var activeSignature = 0;

            for (var i = 0; i < ordered.Count; i++)
            {
                var method = ordered[i];
                var isExact = resolvedMethod is not null && SymbolEqualityComparer.Default.Equals(method, resolvedMethod);
                var isBestGuess = resolvedMethod is null && method.Parameters.Length > activeParam && activeSignature == 0;
                if (isExact || isBestGuess)
                {
                    activeSignature = i;
                }

                var (summary, paramDocs) = ExtractXmlDocs(method);
                var parameters = method.Parameters.Select(p =>
                {
                    paramDocs.TryGetValue(p.Name, out var pDoc);
                    return new ScriptSignatureParameterDto(
                        p.ToDisplayString(ParameterDisplayFormat),
                        pDoc);
                }).ToList();

                var label = method.MethodKind == MethodKind.Constructor
                    ? $"{method.ContainingType.Name}({string.Join(", ", parameters.Select(p => p.Label))})"
                    : method.ToDisplayString(SignatureDisplayFormat);

                signatures.Add(new ScriptSignatureInformationDto(label, summary, parameters));
            }

            return new ScriptSignatureHelpDto(signatures, activeSignature, activeParam);
        }

        private static (string? Summary, Dictionary<string, string> ParamDocs) ExtractXmlDocs(ISymbol symbol)
        {
            var paramDocs = new Dictionary<string, string>(StringComparer.Ordinal);
            var xml = symbol.GetDocumentationCommentXml();
            if (string.IsNullOrWhiteSpace(xml))
            {
                return (null, paramDocs);
            }

            try
            {
                var doc = XDocument.Parse(xml);
                var summary = doc.Root?.Element("summary")?.Value.Trim();
                if (doc.Root is not null)
                {
                    foreach (var paramEl in doc.Root.Elements("param"))
                    {
                        var name = paramEl.Attribute("name")?.Value;
                        var val = paramEl.Value.Trim();
                        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(val))
                        {
                            paramDocs[name] = val;
                        }
                    }
                }

                return (string.IsNullOrWhiteSpace(summary) ? null : summary, paramDocs);
            }
            catch
            {
                return (null, paramDocs);
            }
        }

        private async Task CollectCodeFixesAsync(
            Document doc,
            SemanticModel model,
            TextSpan selectionSpan,
            LinePositionSpan selectionLines,
            List<(CodeAction Action, string Kind, string? DiagnosticCode)> collected,
            CancellationToken cancellationToken)
        {
            var diagnostics = model.GetDiagnostics(cancellationToken: cancellationToken)
                .Where(d => d.Severity != DiagnosticSeverity.Hidden && d.Location.IsInSource)
                .Where(d => DiagnosticMatchesSelection(d, selectionSpan, selectionLines))
                .Take(10)
                .ToList();

            foreach (var diagnostic in diagnostics)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_codeFixersByDiagnostic.TryGetValue(diagnostic.Id, out var fixers))
                {
                    continue;
                }

                foreach (var fixer in fixers)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var actions = new List<CodeAction>();
                    try
                    {
                        var ctx = new CodeFixContext(
                            doc,
                            diagnostic,
                            (action, _) => actions.Add(action),
                            cancellationToken);
                        await fixer.RegisterCodeFixesAsync(ctx).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        // Some internal Roslyn fixers depend on Visual Studio workspace host services.
                    }

                    foreach (var action in FlattenCodeActions(actions))
                    {
                        collected.Add((action, "quickfix", diagnostic.Id));
                    }
                }
            }
        }

        private async Task CollectRefactoringsAsync(
            Document doc,
            TextSpan selectionSpan,
            List<(CodeAction Action, string Kind, string? DiagnosticCode)> collected,
            CancellationToken cancellationToken)
        {
            foreach (var refactoring in _refactorings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var actions = new List<CodeAction>();
                try
                {
                    var ctx = new CodeRefactoringContext(
                        doc,
                        selectionSpan,
                        actions.Add,
                        cancellationToken);
                    await refactoring.ComputeRefactoringsAsync(ctx).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Skip refactorings requiring VS IDE UI services.
                }

                foreach (var action in FlattenCodeActions(actions))
                {
                    collected.Add((action, "refactor", null));
                }

                if (collected.Count >= 30)
                {
                    break;
                }
            }
        }

        private static bool DiagnosticMatchesSelection(
            Diagnostic diagnostic,
            TextSpan selectionSpan,
            LinePositionSpan selectionLines)
        {
            var diagSpan = diagnostic.Location.SourceSpan;
            if (diagSpan.IntersectsWith(selectionSpan))
            {
                return true;
            }

            var diagLines = diagnostic.Location.GetLineSpan();
            return diagLines.StartLinePosition.Line <= selectionLines.End.Line
                && diagLines.EndLinePosition.Line >= selectionLines.Start.Line;
        }

        private static IEnumerable<CodeAction> FlattenCodeActions(IEnumerable<CodeAction> actions)
        {
            foreach (var action in actions)
            {
                if (!action.NestedActions.IsDefaultOrEmpty)
                {
                    foreach (var nested in action.NestedActions)
                    {
                        yield return nested;
                    }
                }
                else
                {
                    yield return action;
                }
            }
        }

        private async Task<IReadOnlyList<ScriptTextEditDto>> MaterializeCodeActionEditsAsync(
            Document originalDoc,
            SourceText originalText,
            CodeAction action,
            CancellationToken cancellationToken)
        {
            try
            {
                var operations = await action.GetOperationsAsync(cancellationToken).ConfigureAwait(false);
                var applyOp = operations.OfType<ApplyChangesOperation>().FirstOrDefault();
                if (applyOp is null)
                {
                    return [];
                }

                var changedDoc = applyOp.ChangedSolution.GetDocument(_scriptDocId);
                if (changedDoc is null)
                {
                    return [];
                }

                return await BuildTextEditsAsync(originalDoc, originalText, changedDoc, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return [];
            }
        }

        private static async Task<IReadOnlyList<ScriptTextEditDto>> BuildTextEditsAsync(
            Document originalDoc,
            SourceText originalText,
            Document changedDoc,
            CancellationToken cancellationToken)
        {
            var changes = await changedDoc.GetTextChangesAsync(originalDoc, cancellationToken).ConfigureAwait(false);
            var edits = new List<ScriptTextEditDto>();
            foreach (var change in changes)
            {
                var lineSpan = originalText.Lines.GetLinePositionSpan(change.Span);
                edits.Add(new ScriptTextEditDto(
                    StartLine: lineSpan.Start.Line + 1,
                    StartColumn: lineSpan.Start.Character + 1,
                    EndLine: lineSpan.End.Line + 1,
                    EndColumn: lineSpan.End.Character + 1,
                    NewText: change.NewText ?? string.Empty));
            }

            return edits;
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

                if (tag is WellKnownTags.Property or WellKnownTags.Method or WellKnownTags.Field or WellKnownTags.Event)
                {
                    return 1;
                }

                if (tag is WellKnownTags.ExtensionMethod)
                {
                    return 2;
                }

                if (tag is WellKnownTags.Keyword)
                {
                    return 3;
                }
            }

            return 4;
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

        private static string FormatCompletionLabel(CompletionItem item)
        {
            return string.Concat(item.DisplayTextPrefix, item.DisplayText, item.DisplayTextSuffix);
        }

        private static ScriptCompletionItemDto MapCompletionItem(CompletionItem item, string itemId)
        {
            var kind = ResolveCompletionKind(item.Tags);
            var sortPrefix = GetTagPriority(item.Tags).ToString("D2", CultureInfo.InvariantCulture);
            return new ScriptCompletionItemDto(
                Label: FormatCompletionLabel(item),
                Kind: kind,
                InsertText: item.DisplayText,
                Detail: string.IsNullOrEmpty(item.InlineDescription) ? null : item.InlineDescription,
                SortText: $"{sortPrefix}_{item.SortText}",
                FilterText: item.FilterText,
                Documentation: null,
                ItemId: itemId);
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
                .Take(120))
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
