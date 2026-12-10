using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace Zenject.SourceGeneration
{
    // Everything the emitter needs about one type. All expressions are C# source text.
    internal sealed class TypeModel
    {
        public INamedTypeSymbol Symbol;
        public string FullName;
        public string ClassName;

        // True when the analyzed type is declared partial. The generated info then lives inside
        // the type itself, so it can reach private and protected members.
        public bool IsPartial;
        public string GetterExpression;      // registry entry that returns the InjectTypeInfo
        public string FactoryExpression; // null when the type has no constructor factory
        public List<ParameterModel> ConstructorParameters = new List<ParameterModel>();
        public List<MethodModel> Methods = new List<MethodModel>();
        public List<MemberModel> Members = new List<MemberModel>();
    }

    internal sealed class ParameterModel
    {
        public string TypeName;
        public string Name;
        public bool Optional;
        public string IdExpression;           // null when there is no identifier
        public string SourceExpression;       // global::Zenject.InjectSources.Any etc.
        public string DefaultValueExpression; // null when there is no default value
    }

    internal sealed class MethodModel
    {
        public string Name;
        public string InvokeExpression;       // method call on "this" with casts, no receiver
        public List<ParameterModel> Parameters = new List<ParameterModel>();
    }

    internal sealed class MemberModel
    {
        public string SetterBody;             // assignment without receiver, e.g. ".Foo = (X)value"
        public ParameterModel Info;           // member name and type
    }
}
