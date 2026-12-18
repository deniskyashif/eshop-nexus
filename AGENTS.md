# Agent Instructions

Keep changes consistent with nearby code and any more specific instructions in the relevant directory.

## C# Formatting

Use a maximum line length of 120 characters and 4 spaces for indentation. Apply these patterns when writing or modifying C# code.

### Method Chains

Put each chained method call on a new line after the dot. Keep the opening parenthesis on the method-name line. Indent parameters by 4 spaces and place the closing parenthesis with the last parameter or on its own line when the call is complex.

```csharp
return serviceA
	.MethodB()
	.MethodC(
		parameter1,
		parameter2)
	.MethodD();
```

### Record and Class Definitions

Keep the opening parenthesis on the `record` or `class` line. Put each parameter or property on its own line, indented by 4 spaces, and put the closing parenthesis and semicolon on a new line.

```csharp
public sealed record MyRecord(
	string Property1,
	string Property2,
	int Property3,
	IReadOnlyList<string> Options,
	string? Error = null);
```

### Calls with Multiple Parameters

Keep the opening parenthesis on the call line. Put each parameter on its own line, indented by 4 spaces, and put the closing parenthesis on a new line. Expand nested complex objects onto separate lines.

```csharp
var instance = new MyClass(
	parameter1,
	parameter2,
	parameter3);
```

### Long Descriptions and String Attributes

Use concatenation for straightforward strings and verbatim or raw strings for complex multiline text. Break at logical points and preserve consistent indentation.

```csharp
[Description("First part of the description that " +
	"continues on the next line.")]
```

```csharp
[Description("""
	This is a longer, multi-sentence description.
	It spans multiple lines for clarity.
	""")]
```

### Complex Conditional Expressions

Put ternary results on separate lines. Indent nested ternaries progressively so each branch is clear.

```csharp
var result = condition1 == true
	? Expression.ReturnValue1()
	: condition2 == true
		? Expression.ReturnValue2()
		: Expression.DefaultValue();
```

### Dictionary and Collection Initializers

Put each entry on a new line, indented by 4 spaces. Keep complex values on separate lines.

```csharp
var dict = new Dictionary<string, object>
{
	["key1"] = value1,
	["key2"] = value2,
	["key3"] = new ComplexObject(
		param1,
		param2)
};
```

### Lambda Expressions

Keep simple lambdas on one line. Use a multiline body with braces for complex lambdas.

```csharp
action.Do(x => x.Property);
```

```csharp
await operation.RunAsync(async ct =>
{
	await DoSomethingAsync(ct);
	return result;
});
```

### LINQ Chains

Put each LINQ method on its own line with 4-space indentation. Expand complex anonymous types and put the terminal operation on its own line.

```csharp
var result = collection
	.Where(item => item.IsValid)
	.Select(item => new
	{
		Id = item.Id,
		Name = item.Name
	})
	.OrderBy(x => x.Name)
	.ToList();
```

### Generic Types with Long Parameters

Keep generic type parameters on the same line when practical. Break method parameters onto separate lines when needed.

```csharp
var value = container.GetValue<ComplexType, AnotherType, ThirdType>(
	parameter1,
	parameter2);
```

### Keep These on One Line When Practical

- String constants and literals
- Short expressions and simple method calls
- JSON or XML content
- URLs and URIs
