using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Zenject.SourceGeneration
{
    [Generator]
    public sealed class ZenjectInjectSourceGenerator : ISourceGenerator
    {
        public void Initialize(GeneratorInitializationContext context)
        {
            context.RegisterForSyntaxNotifications(() => new InjectSyntaxReceiver());
        }

        public void Execute(GeneratorExecutionContext context)
        {
            var receiver = context.SyntaxReceiver as InjectSyntaxReceiver;

            if (receiver == null)
            {
                return;
            }

            var injectAttributeBase = context.Compilation.GetTypeByMetadataName("Zenject.InjectAttributeBase");
            var injectTypeInfo = context.Compilation.GetTypeByMetadataName("Zenject.InjectTypeInfo");

            if (injectAttributeBase == null || injectTypeInfo == null)
            {
                // Zenject is not referenced by this compilation.
                return;
            }

            var analyzer = new InjectTypeAnalyzer(context.Compilation, injectAttributeBase);
            var models = new List<TypeModel>();
            var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);

            foreach (var declaration in receiver.Candidates)
            {
                var semanticModel = context.Compilation.GetSemanticModel(declaration.SyntaxTree);
                var symbol = semanticModel.GetDeclaredSymbol(declaration) as INamedTypeSymbol;

                if (symbol == null || !seen.Add(symbol))
                {
                    continue;
                }

                var model = analyzer.TryAnalyze(symbol);

                if (model != null)
                {
                    models.Add(model);
                }
            }

            if (models.Count == 0)
            {
                return;
            }

            models.Sort((a, b) => string.CompareOrdinal(a.FullName, b.FullName));

            for (var i = 0; i < models.Count; i++)
            {
                var model = models[i];
                model.ClassName = "__ZenInjectInfo" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                model.GetterExpression = model.IsPartial
                    ? model.FullName + "." + CodeEmitter.NestedInfoClassName + ".Get"
                    : model.ClassName + ".Get";
            }

            var source = CodeEmitter.Emit(models);
            context.AddSource("Zenject.GeneratedInjectTypeInfo.g.cs", SourceText.From(source, Encoding.UTF8));
        }

        sealed class InjectSyntaxReceiver : ISyntaxReceiver
        {
            public List<TypeDeclarationSyntax> Candidates { get; } = new List<TypeDeclarationSyntax>();

            public void OnVisitSyntaxNode(SyntaxNode node)
            {
                var type = node as TypeDeclarationSyntax;

                if (type == null)
                {
                    return;
                }

                // Cheap filter: only types with an attribute whose name mentions "Inject".
                // Types with custom inject attributes fall back to the reflection path.
                foreach (var attribute in type.DescendantNodes().OfType<AttributeSyntax>())
                {
                    if (attribute.Name.ToString().IndexOf("Inject", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        Candidates.Add(type);
                        return;
                    }
                }
            }
        }
    }
}
