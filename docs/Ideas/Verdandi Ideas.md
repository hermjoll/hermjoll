Some ideas for Verdandi:

## Syntax

The syntax should be like Pony or Oberon or Austral. It should be geared toward easy line edits; i.e. no weird comma or parentheses or brackets on the same lines as code.  If a structure or function declaration can't fit on one line, its parameters should each be on a separate line. Let's have `end` everywhere to make parsing less ambiguous.

```
struct MinimalStruct has f : Array[4, i64] end

struct DependentAndGenericStruct
where
  n : i32
  t <: (i32 | Array[n, i64])
has
  f : t
end

let dags = DependentAndGenericStruct
	with
		f = 123
	end

interface IFoo
has
	func DoSomething yields bool end
end

struct StructThatImplements
has
	f : 123
implements IFoo
	func DoSomething ret f < 256 end
implement IBar
	func SomethingElse ret baz end
end

func MinimalFunc n : i32 yields i32 ret n + 1 end

func MoreComplicatedFunction
	m : i32
	v : i32
	a : Array[n, t]
where
	n : i32	
	t <: (string | None)
needs
	(m >= 0) and (m < n)
yields i32
	ret a.slice(0, m) * v
end

// note the type parameters are inferred
var mcfr = MoreComplicatedFunction
	(
		m = 3,
		v = 2,
		a = Array[5, i32],
	)
```

An initial underscore marks a field as private -- it can only be referenced by code in the same namespace.
## Constraints

The `where` clauses on structs serve to declare dependent value and type parameters and constrain them either to a particular type `:` or a subtype `<:`.

When using structs or functions, types are inferred as much as possible. Dependent value parameters must be provided, of course.
## Namespaces

Namespaces should be in a file-system-like hierarchy like Pony, so that I can say `import ../foo`. A namespace at the start is the name of a directory, like Pony; later this will become a metadata label on the file object and organize code browsing a la SmallTalk.

## Memory

Use type annotations like in [[Some Ideas from Claude]] to indicate regions, const-ness, etc. Do we need variable immutability (e.g. `let` vs `var`)?
## Storage

Code should be stored content-addressable by a hash of the AST, as in Unison, and incrementally compiled from a code store.
## Types

The type system should have linear and plain types with borrowing like Austral.

Should there be tuples? There should be union (`(MyStruct & IDebug)` ) and intersection (`(i32 | None)`) types. When canonicalizing these, transform them into a disjunctive normal form with terms ordered by name.
## Effects

Things like IO and error handling should be effects. Not sure how this should be done. I have some weird ideas about two-dimensional syntax. In the case of error handling:

```
func CanThrow
	n : i32
yields i32
does Error
	throw Error with msg = "foo" end
end

let bar = 123
let baz =
	CanThrow(bar) \ let qux = 345
		          \ baz = qux * 2
// baz is 690
```

The idea is that the happy path goes down the left hand side and is easily readable, while error handling (or other effect handling) happens in boxes on the right hand side, with explicit arrows or something that indicate to which scope it applies. This is easily done in a visual code editor; not so sure about text.
## Actors?

Do we need actors a la Pony? All our code is implicitly parallel because interaction nets. Are actors still a useful organizational principle? Also do we have multiple actors within a "process" (whatever we end up calling this level of abstraction), or is an actor and a process the same thing. I'd eventually like to have distributed processes/actors/thingies so that processing can be spread out over machines -- we already do this over the tiles in the CPU, can we extend this to the network also?
## Misc

When calling a function, you cannot pass an anonymous value, unless you're passing a single variable whose name is the same as that of the parameter.

```
func MyFunc
	n : i32
yield
	ret n + 2	
end

var m = 123
var o = MyFunc(n = m)
var n = 345
var p = MyFunc(n)
var q = MyFunc
(
	n = 1 + 2
)
```
