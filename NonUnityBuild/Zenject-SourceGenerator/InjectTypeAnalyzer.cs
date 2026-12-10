using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Zenject.SourceGeneration
{
    // Turns an [Inject] type into a TypeModel. Returns null when the type must stay on the
    // runtime reflection path (several constructors, structs, and so on). Private and protected
    // members are supported when the type is declared partial.
    internal sealed class InjectTypeAnalyzer
    {
        const string AnySource = "global::Zenject.InjectSources.Any";

        readonly INamedTypeSymbol _injectAttributeBase;
        readonly INamedTypeSymbol _componentType;
        readonly INamedTypeSymbol _scriptableObjectType;
        readonly INamedTypeSymbol _injectSourcesType;

        static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat;

        public InjectTypeAnalyzer(Compilation compilation, INamedTypeSymbol injectAttributeBase)
        {
            _injectAttributeBase = injectAttributeBase;
            _componentType = compilation.GetTypeByMetadataName("UnityEngine.Component");
            _scriptableObjectType = compilation.GetTypeByMetadataName("UnityEngine.ScriptableObject");
            _injectSourcesType = compilation.GetTypeByMetadataName("Zenject.InjectSources");
        }

        public TypeModel TryAnalyze(INamedTypeSymbol type)
        {
            if (!IsSupportedType(type))
            {
                return null;
            }

            var isPartial = IsPartialType(type);
            var fields = new List<MemberModel>();
            var properties = new List<MemberModel>();
            var methods = new List<MethodModel>();

            if (!TryAnalyzeMembers(type, isPartial, fields, properties, methods))
            {
                return null;
            }

            var model = new TypeModel
            {
                Symbol = type,
                FullName = type.ToDisplayString(TypeFormat),
                IsPartial = isPartial,
            };

            if (!TryAnalyzeConstructor(type, isPartial, model))
            {
                return null;
            }

            if (fields.Count == 0 && properties.Count == 0 && methods.Count == 0
                && model.ConstructorParameters.Count == 0)
            {
                // Nothing to inject here. The reflection path produces empty info for this type.
                return null;
            }

            model.Members.AddRange(fields);
            // Reflection lists fields before properties. Keep the same injection order.
            model.Members.AddRange(properties);
            model.Methods.AddRange(methods);

            return model;
        }

        bool IsSupportedType(INamedTypeSymbol type)
        {
            if (type.TypeKind != TypeKind.Class || type.IsStatic || type.IsRecord)
            {
                return false;
            }

            if (type.Arity != 0 || type.ContainingType != null && HasGenericContainingType(type))
            {
                return false;
            }

            if (IsFileLocal(type))
            {
                return false;
            }

            if (!IsAccessible(type))
            {
                return false;
            }

            if (IsInUnityEngineNamespace(type))
            {
                return false;
            }

            // ScriptableObject subclasses cannot use "new T()" from generated code.
            if (_scriptableObjectType != null && DerivesFrom(type, _scriptableObjectType))
            {
                return false;
            }

            return true;
        }

        static bool HasGenericContainingType(INamedTypeSymbol type)
        {
            for (var containing = type.ContainingType; containing != null; containing = containing.ContainingType)
            {
                if (containing.Arity != 0 || !IsAccessible(containing))
                {
                    return true;
                }
            }

            return false;
        }

        // Returns true when every declaration of the type, and of the types that contain it, has
        // the partial modifier. The generated code is then added as one more part of the type.
        static bool IsPartialType(INamedTypeSymbol type)
        {
            if (type.IsRecord)
            {
                return false;
            }

            var references = type.DeclaringSyntaxReferences;

            if (references.Length == 0)
            {
                return false;
            }

            foreach (var reference in references)
            {
                var declaration = reference.GetSyntax() as TypeDeclarationSyntax;

                if (declaration == null || !declaration.Modifiers.Any(m => m.Text == "partial"))
                {
                    return false;
                }
            }

            for (var containing = type.ContainingType; containing != null; containing = containing.ContainingType)
            {
                if (!IsPartialType(containing))
                {
                    return false;
                }
            }

            return true;
        }

        bool TryAnalyzeConstructor(INamedTypeSymbol type, bool isPartial, TypeModel model)
        {
            if (type.IsAbstract)
            {
                model.FactoryExpression = null;
                return true;
            }

            // Zenject never calls a constructor for components.
            if (_componentType != null && DerivesFrom(type, _componentType))
            {
                model.FactoryExpression = null;
                return true;
            }

            IMethodSymbol selected = null;
            var constructors = type.InstanceConstructors;
            var injectConstructors = constructors.Where(c => HasInjectAttribute(c)).ToList();

            if (injectConstructors.Count > 1)
            {
                // The reflection path throws for this. Let it throw.
                return false;
            }

            if (injectConstructors.Count == 1)
            {
                selected = injectConstructors[0];
            }
            else if (constructors.Length == 1)
            {
                selected = constructors[0];
            }
            else if (constructors.Length > 1)
            {
                // Constructor choice depends on the runtime ConstructorChoiceStrategy setting.
                // Keep such types on the reflection path.
                return false;
            }

            if (selected == null)
            {
                model.FactoryExpression = "args => global::System.Activator.CreateInstance(typeof(" + model.FullName + "), new object[0])";
                return true;
            }

            // A partial type can call its own private constructors from the generated part.
            if (!isPartial && !IsAccessible(selected.DeclaredAccessibility))
            {
                return false;
            }

            if (!TryValidateInjectAttributeOnMethodOrConstructor(selected))
            {
                return false;
            }

            if (!TryAnalyzeParameters(selected.Parameters, model.ConstructorParameters))
            {
                return false;
            }

            var arguments = new string[model.ConstructorParameters.Count];

            for (var i = 0; i < arguments.Length; i++)
            {
                arguments[i] = "(" + model.ConstructorParameters[i].TypeName + ")args[" + i.ToString(CultureInfo.InvariantCulture) + "]";
            }

            model.FactoryExpression = "args => new " + model.FullName + "(" + string.Join(", ", arguments) + ")";
            return true;
        }

        bool TryAnalyzeMembers(
            INamedTypeSymbol type,
            bool isPartial,
            List<MemberModel> fields,
            List<MemberModel> properties,
            List<MethodModel> methods)
        {
            foreach (var member in type.GetMembers())
            {
                if (member.IsStatic)
                {
                    continue;
                }

                var field = member as IFieldSymbol;

                if (field != null)
                {
                    AttributeData attribute;
                    bool multiple;

                    if (!TryGetInjectAttribute(field, out attribute, out multiple))
                    {
                        if (multiple)
                        {
                            return false;
                        }

                        continue;
                    }

                    if (field.IsConst || field.IsReadOnly || field.IsImplicitlyDeclared)
                    {
                        return false;
                    }

                    if (!isPartial && !IsAccessible(field.DeclaredAccessibility))
                    {
                        return false;
                    }

                    if (!IsAccessibleType(field.Type))
                    {
                        return false;
                    }

                    ParameterModel info;

                    if (!TryCreateMemberInfo(field.Name, field.Type, attribute, out info))
                    {
                        return false;
                    }

                    fields.Add(new MemberModel
                    {
                        SetterBody = "." + field.Name + " = (" + TypeRef(field.Type) + ")value",
                        Info = info,
                    });

                    continue;
                }

                var property = member as IPropertySymbol;

                if (property != null)
                {
                    AttributeData attribute;
                    bool multiple;

                    if (!TryGetInjectAttribute(property, out attribute, out multiple))
                    {
                        if (multiple)
                        {
                            return false;
                        }

                        continue;
                    }

                    if (property.IsIndexer || property.SetMethod == null)
                    {
                        return false;
                    }

                    if (!isPartial
                        && (!IsAccessible(property.DeclaredAccessibility)
                            || !IsAccessible(property.SetMethod.DeclaredAccessibility)))
                    {
                        return false;
                    }

                    if (!IsAccessibleType(property.Type))
                    {
                        return false;
                    }

                    ParameterModel info;

                    if (!TryCreateMemberInfo(property.Name, property.Type, attribute, out info))
                    {
                        return false;
                    }

                    properties.Add(new MemberModel
                    {
                        SetterBody = "." + property.Name + " = (" + TypeRef(property.Type) + ")value",
                        Info = info,
                    });

                    continue;
                }

                var method = member as IMethodSymbol;

                if (method == null || method.MethodKind != MethodKind.Ordinary)
                {
                    continue;
                }

                AttributeData methodAttribute;
                bool methodMultiple;

                if (!TryGetInjectAttribute(method, out methodAttribute, out methodMultiple))
                {
                    if (methodMultiple)
                    {
                        return false;
                    }

                    continue;
                }

                if (method.Arity != 0
                    || (!isPartial && !IsAccessible(method.DeclaredAccessibility))
                    || !TryValidateInjectAttributeOnMethodOrConstructor(method))
                {
                    return false;
                }

                var parameters = new List<ParameterModel>();

                if (!TryAnalyzeParameters(method.Parameters, parameters))
                {
                    return false;
                }

                var arguments = new string[parameters.Count];

                for (var i = 0; i < arguments.Length; i++)
                {
                    arguments[i] = "(" + parameters[i].TypeName + ")args[" + i.ToString(CultureInfo.InvariantCulture) + "]";
                }

                methods.Add(new MethodModel
                {
                    Name = method.Name,
                    InvokeExpression = method.Name + "(" + string.Join(", ", arguments) + ")",
                    Parameters = parameters,
                });
            }

            return true;
        }

        bool TryAnalyzeParameters(IEnumerable<IParameterSymbol> parameters, List<ParameterModel> result)
        {
            foreach (var parameter in parameters)
            {
                if (parameter.RefKind != RefKind.None || parameter.Type.TypeKind == TypeKind.Pointer)
                {
                    return false;
                }

                if (!IsAccessibleType(parameter.Type))
                {
                    return false;
                }

                AttributeData attribute;
                bool multiple;

                if (!TryGetInjectAttribute(parameter, out attribute, out multiple))
                {
                    if (multiple)
                    {
                        return false;
                    }

                    attribute = null;
                }

                var options = new InjectOptions { SourceExpression = AnySource };

                if (attribute != null && !TryReadOptions(attribute, out options))
                {
                    return false;
                }

                var model = new ParameterModel
                {
                    TypeName = TypeRef(parameter.Type),
                    Name = parameter.Name,
                    Optional = options.Optional,
                    IdExpression = options.IdExpression,
                    SourceExpression = options.SourceExpression ?? AnySource,
                };

                if (parameter.HasExplicitDefaultValue)
                {
                    model.Optional = true;
                    model.DefaultValueExpression = EmitDefaultValue(parameter);

                    if (model.DefaultValueExpression == null)
                    {
                        return false;
                    }
                }

                result.Add(model);
            }

            return true;
        }

        bool TryCreateMemberInfo(string name, ITypeSymbol type, AttributeData attribute, out ParameterModel info)
        {
            info = null;

            InjectOptions options;

            if (!TryReadOptions(attribute, out options))
            {
                return false;
            }

            info = new ParameterModel
            {
                TypeName = TypeRef(type),
                Name = name,
                Optional = options.Optional,
                IdExpression = options.IdExpression,
                SourceExpression = options.SourceExpression ?? AnySource,
            };

            return true;
        }

        bool TryValidateInjectAttributeOnMethodOrConstructor(IMethodSymbol method)
        {
            AttributeData attribute;
            bool multiple;

            if (!TryGetInjectAttribute(method, out attribute, out multiple))
            {
                return !multiple;
            }

            InjectOptions options;

            if (!TryReadOptions(attribute, out options))
            {
                return false;
            }

            // Zenject asserts that constructor and method attributes do not set these.
            return !options.Optional && options.IdExpression == null && options.SourceExpression == AnySource;
        }

        bool TryReadOptions(AttributeData attribute, out InjectOptions options)
        {
            options = new InjectOptions { SourceExpression = AnySource };

            var className = attribute.AttributeClass.ToDisplayString();

            if (className == "Zenject.InjectOptionalAttribute")
            {
                options.Optional = true;
            }
            else if (className == "Zenject.InjectLocalAttribute")
            {
                options.SourceExpression = "global::Zenject.InjectSources.Local";
            }
            else if (className != "Zenject.InjectAttribute")
            {
                // Custom attribute registered with AddCustomInjectAttribute.
                return false;
            }

            foreach (var pair in attribute.NamedArguments)
            {
                if (pair.Key == "Optional")
                {
                    if (!(pair.Value.Value is bool))
                    {
                        return false;
                    }

                    options.Optional = (bool)pair.Value.Value;
                }
                else if (pair.Key == "Source")
                {
                    if (_injectSourcesType == null)
                    {
                        return false;
                    }

                    var name = GetEnumMemberName(_injectSourcesType, pair.Value.Value);

                    if (name == null)
                    {
                        return false;
                    }

                    options.SourceExpression = "global::Zenject.InjectSources." + name;
                }
                else if (pair.Key == "Id")
                {
                    if (pair.Value.IsNull)
                    {
                        continue;
                    }

                    var expression = FormatConstant(pair.Value);

                    if (expression == null)
                    {
                        return false;
                    }

                    options.IdExpression = expression;
                }
            }

            return true;
        }

        static string GetEnumMemberName(INamedTypeSymbol enumType, object value)
        {
            foreach (var field in enumType.GetMembers().OfType<IFieldSymbol>())
            {
                if (field.HasConstantValue && field.ConstantValue != null && value != null
                    && field.ConstantValue.ToString() == value.ToString())
                {
                    return field.Name;
                }
            }

            return null;
        }

        static string FormatConstant(TypedConstant constant)
        {
            if (constant.IsNull)
            {
                return "null";
            }

            if (constant.Kind == TypedConstantKind.Primitive)
            {
                return FormatPrimitive(constant.Value);
            }

            if (constant.Kind == TypedConstantKind.Enum)
            {
                var enumType = constant.Type as INamedTypeSymbol;

                if (enumType == null || !IsAccessibleType(enumType))
                {
                    return null;
                }

                var underlying = NormalizeEnumValue(constant.Value);

                if (underlying == null)
                {
                    return null;
                }

                return "(" + TypeRef(enumType) + ")" + FormatPrimitive(underlying);
            }

            if (constant.Kind == TypedConstantKind.Type)
            {
                var type = constant.Value as ITypeSymbol;

                if (type == null || !IsAccessibleType(type))
                {
                    return null;
                }

                return "typeof(" + TypeRef(type) + ")";
            }

            return null;
        }

        static string EmitDefaultValue(IParameterSymbol parameter)
        {
            var value = parameter.ExplicitDefaultValue;

            if (value == null)
            {
                return "null";
            }

            var type = parameter.Type;

            if (type.TypeKind == TypeKind.Enum)
            {
                return IsAccessibleType(type) ? "(" + TypeRef(type) + ")" + FormatPrimitive(value) : null;
            }

            var named = type as INamedTypeSymbol;

            if (named != null && named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            {
                var underlying = named.TypeArguments[0];

                if (underlying.TypeKind == TypeKind.Enum)
                {
                    return IsAccessibleType(underlying)
                        ? "(" + TypeRef(named) + ")(" + TypeRef(underlying) + ")" + FormatPrimitive(value)
                        : null;
                }
            }

            return FormatPrimitive(value);
        }

        static object NormalizeEnumValue(object value)
        {
            if (value == null)
            {
                return null;
            }

            var type = value.GetType();

            return type.IsEnum
                ? Convert.ChangeType(value, Enum.GetUnderlyingType(type), CultureInfo.InvariantCulture)
                : value;
        }

        static string FormatPrimitive(object value)
        {
            if (value == null)
            {
                return "null";
            }

            try
            {
                return Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatPrimitive(value, true, false);
            }
            catch (Exception)
            {
                return null;
            }
        }

        bool TryGetInjectAttribute(ISymbol symbol, out AttributeData attribute, out bool multiple)
        {
            attribute = null;
            multiple = false;

            foreach (var candidate in symbol.GetAttributes())
            {
                if (candidate.AttributeClass == null || !DerivesFrom(candidate.AttributeClass, _injectAttributeBase))
                {
                    continue;
                }

                if (attribute != null)
                {
                    multiple = true;
                    return false;
                }

                attribute = candidate;
            }

            return attribute != null;
        }

        bool HasInjectAttribute(ISymbol symbol)
        {
            foreach (var attribute in symbol.GetAttributes())
            {
                if (attribute.AttributeClass != null && DerivesFrom(attribute.AttributeClass, _injectAttributeBase))
                {
                    return true;
                }
            }

            return false;
        }

        static bool DerivesFrom(INamedTypeSymbol type, INamedTypeSymbol baseType)
        {
            for (var current = type; current != null; current = current.BaseType)
            {
                if (SymbolEqualityComparer.Default.Equals(current, baseType))
                {
                    return true;
                }
            }

            return false;
        }

        static bool IsAccessible(ISymbol symbol)
        {
            return IsAccessible(symbol.DeclaredAccessibility);
        }

        static bool IsAccessible(Accessibility accessibility)
        {
            return accessibility == Accessibility.Public
                || accessibility == Accessibility.Internal
                || accessibility == Accessibility.ProtectedOrInternal;
        }

        static bool IsAccessibleType(ITypeSymbol type)
        {
            if (type == null || type.TypeKind == TypeKind.TypeParameter
                || type.TypeKind == TypeKind.Pointer || type.TypeKind == TypeKind.FunctionPointer)
            {
                return false;
            }

            var array = type as IArrayTypeSymbol;

            if (array != null)
            {
                return IsAccessibleType(array.ElementType);
            }

            var named = type as INamedTypeSymbol;

            if (named == null || named.IsAnonymousType || !IsAccessible(named.DeclaredAccessibility))
            {
                return false;
            }

            for (var containing = named.ContainingType; containing != null; containing = containing.ContainingType)
            {
                if (!IsAccessible(containing.DeclaredAccessibility))
                {
                    return false;
                }
            }

            foreach (var argument in named.TypeArguments)
            {
                if (!IsAccessibleType(argument))
                {
                    return false;
                }
            }

            return true;
        }

        static bool IsFileLocal(INamedTypeSymbol type)
        {
            foreach (var reference in type.DeclaringSyntaxReferences)
            {
                var declaration = reference.GetSyntax() as TypeDeclarationSyntax;

                if (declaration != null && declaration.Modifiers.Any(m => m.Text == "file"))
                {
                    return true;
                }
            }

            return false;
        }

        static bool IsInUnityEngineNamespace(INamedTypeSymbol type)
        {
            for (var ns = type.ContainingNamespace; ns != null && !ns.IsGlobalNamespace; ns = ns.ContainingNamespace)
            {
                if (ns.Name.IndexOf("UnityEngine", StringComparison.Ordinal) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        static string TypeRef(ITypeSymbol type)
        {
            return type.ToDisplayString(TypeFormat);
        }

        struct InjectOptions
        {
            public bool Optional;
            public string IdExpression;
            public string SourceExpression;
        }
    }
}
