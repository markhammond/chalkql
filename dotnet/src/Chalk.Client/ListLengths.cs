using System.Collections;
using Chalk.Execution.Operators;
using Chalk.Ir;
using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace Chalk.Client;

/// <summary>
/// Writes a plan made for lists of some lengths as the plan for lists of others, so a list parameter
/// needs the planner once and not once for each length (D409, design 96).
/// </summary>
/// <remarks>
/// <para>
/// The planner sees a list as one placeholder for each element (D29), and treats the elements alike: it
/// knows nothing about one that it does not know about the rest. So they stand in its plan as a run of
/// siblings that differ only in the element they name: the options of an <c>IN</c>, the terms of an
/// <c>AND</c> or an <c>OR</c>, the ranges of an index lookup, the placeholders of a database's query.
/// Another length is the same run, longer or shorter.
/// </para>
/// <para>
/// Those four are the only places a run is written in. An element anywhere else, a run with an element
/// missing, or siblings that differ in anything but the element give null, and the caller plans that
/// length. So a plan shape this class has not met costs a planner round trip and never a wrong row.
/// </para>
/// <para>
/// The plan must be for three elements or more. One element reads as <c>x = ?</c>, which finds at most
/// one row on a unique key and is planned as such; and two show only one separator in a database's query,
/// which could be anything, where three show that it repeats.
/// </para>
/// </remarks>
internal static class ListLengths
{
    /// <summary>The fewest elements a plan can be written for other lengths from.</summary>
    public const int Fewest = 3;

    /// <summary>
    /// <paramref name="plan"/>, made for the placeholders <paramref name="from"/>, as the plan for
    /// <paramref name="to"/>: the same statement rendered for lists of other lengths. Null when the plan
    /// cannot be written so.
    /// </summary>
    /// <param name="plan">The planner's plan, which is not changed.</param>
    /// <param name="from">The placeholders it was planned for.</param>
    /// <param name="to">The placeholders it is wanted for.</param>
    /// <param name="maxInList">The most elements a source takes in an <c>IN</c> list, by its id.</param>
    public static Plan? Write(
        Plan plan, IReadOnlyList<PlaceholderSlot> from, IReadOnlyList<PlaceholderSlot> to, Func<string, int> maxInList)
    {
        if (Runs.Between(from, to) is not { } runs || !runs.OfOneType(plan.ParameterTypes))
        {
            return null;
        }

        var written = plan.Clone();
        var types = runs.Types(plan.ParameterTypes).ToList();
        written.ParameterTypes.Clear();
        written.ParameterTypes.AddRange(types);
        if (!new Writer(runs, maxInList).Write(written))
        {
            return null;
        }

        written.PlanDigest = PlanDigest.Compute(written);
        return written;
    }

    /// <summary>
    /// How one rendering's placeholders stand in another. Each use of a list parameter whose length
    /// changes is a run of elements; every other placeholder is one the two renderings share.
    /// </summary>
    private sealed class Runs
    {
        private const int Shared = -1;

        /// <summary>The run each placeholder of the plan belongs to, or <see cref="Shared"/>.</summary>
        private readonly int[] _run;

        /// <summary>Its element in that run; or, for a shared placeholder, its number in the new rendering.</summary>
        private readonly int[] _at;

        private readonly List<Run> _runs;
        private readonly int _count;

        private Runs(int[] run, int[] at, List<Run> runs, int count) => (_run, _at, _runs, _count) = (run, at, runs, count);

        private readonly record struct Run(int From, int Length, int To, int NewLength);

        public static Runs? Between(IReadOnlyList<PlaceholderSlot> from, IReadOnlyList<PlaceholderSlot> to)
        {
            var run = new int[from.Count];
            var at = new int[from.Count];
            var runs = new List<Run>();
            var (i, j) = (0, 0);
            while (i < from.Count && j < to.Count)
            {
                var length = LengthAt(from, i);
                var wanted = LengthAt(to, j);
                if (from[i].ParameterIndex != to[j].ParameterIndex || from[i].ElementIndex != to[j].ElementIndex)
                {
                    return null;
                }

                if (length == wanted)
                {
                    for (var e = 0; e < length; e++)
                    {
                        (run[i + e], at[i + e]) = (Shared, j + e);
                    }
                }
                else if (length < 2)
                {
                    // One element is not a run: `x = ?` says more than `x IN (…)` does.
                    return null;
                }
                else
                {
                    for (var e = 0; e < length; e++)
                    {
                        (run[i + e], at[i + e]) = (runs.Count, e);
                    }

                    runs.Add(new Run(i, length, j, wanted));
                }

                i += length;
                j += wanted;
            }

            return i == from.Count && j == to.Count ? new Runs(run, at, runs, to.Count) : null;
        }

        /// <summary>How many placeholders the use of a parameter that starts at <paramref name="start"/> fills.</summary>
        private static int LengthAt(IReadOnlyList<PlaceholderSlot> slots, int start)
        {
            if (slots[start].ElementIndex < 0)
            {
                return 1;
            }

            var end = start + 1;
            while (end < slots.Count
                && slots[end].ParameterIndex == slots[start].ParameterIndex
                && slots[end].ElementIndex == end - start)
            {
                end++;
            }

            return end - start;
        }

        /// <summary>Whether the planner read every element of each run as one type.</summary>
        public bool OfOneType(IReadOnlyList<Ir.Type> types) =>
            types.Count == _run.Length
            && _runs.All(r => Enumerable.Range(r.From, r.Length).All(i => types[i].Equals(types[r.From])));

        /// <summary>The type of each placeholder of the new rendering.</summary>
        public IEnumerable<Ir.Type> Types(IReadOnlyList<Ir.Type> types)
        {
            var written = new Ir.Type[_count];
            for (var i = 0; i < _run.Length; i++)
            {
                if (_run[i] == Shared)
                {
                    written[_at[i]] = types[i].Clone();
                }
            }

            foreach (var run in _runs)
            {
                for (var e = 0; e < run.NewLength; e++)
                {
                    written[run.To + e] = types[run.From].Clone();
                }
            }

            return written;
        }

        /// <summary>The run and element placeholder <paramref name="index"/> is, or null for a shared one.</summary>
        public (int Run, int Element)? ElementOf(uint index) =>
            _run[index] == Shared ? null : (_run[index], _at[index]);

        public int Length(int run) => _runs[run].Length;

        public int NewLength(int run) => _runs[run].NewLength;

        /// <summary>A shared placeholder's number in the new rendering.</summary>
        public uint Moved(uint index) => (uint)_at[index];

        /// <summary>The number of an element in the new rendering.</summary>
        public uint Moved(int run, int element) => (uint)(_runs[run].To + element);

        /// <summary>The number of an element in the plan's own rendering.</summary>
        public uint Planned(int run, int element) => (uint)(_runs[run].From + element);
    }

    /// <summary>Rewrites one plan in place. A false from any part of it gives the plan up.</summary>
    private sealed class Writer(Runs runs, Func<string, int> maxInList)
    {
        /// <summary>The element each run stands at, inside the sibling written for it.</summary>
        private readonly Dictionary<int, int> _standing = [];

        /// <summary>The most elements an <c>IN</c> list may have here: a source's limit, inside its query.</summary>
        private int _longest = int.MaxValue;

        public bool Write(IMessage message)
        {
            switch (message)
            {
                case DynamicParam parameter:
                    return Move(parameter);

                case RemoteQuery query:
                    return Write(query);

                case Rel { KindCase: Rel.KindOneofCase.Read } rel:
                    return Within(rel.Read.Table?.SourceId ?? string.Empty, () => Fields(rel));

                case Expr expr:
                    if (!Fields(expr))
                    {
                        return false;
                    }

                    // Conditions that were one to an element, for a list of one: the condition itself.
                    if (expr.Call is { Function: FunctionId.And or FunctionId.Or, Args: [var only] })
                    {
                        expr.Call = null;
                        expr.MergeFrom(only);
                    }

                    return true;

                default:
                    return Fields(message);
            }
        }

        private bool Fields(IMessage message)
        {
            foreach (var field in message.Descriptor.Fields.InDeclarationOrder())
            {
                if (field.FieldType != FieldType.Message)
                {
                    continue;
                }

                var held = field.Accessor.GetValue(message);
                switch (held)
                {
                    case null:
                        continue;
                    case IMessage inner when !Write(inner):
                        return false;
                    case IList siblings when !Write(siblings, Repeats(message, field)):
                        return false;
                    case IDictionary { Count: > 0 }:
                        return false;
                }
            }

            return message is not InList list || list.Options.Count <= _longest;
        }

        /// <summary>
        /// Whether siblings in <paramref name="field"/> may repeat for each element of a list: where they
        /// are alternatives, or conditions that all hold, so that one more is one more element and nothing
        /// else.
        /// </summary>
        private static bool Repeats(IMessage message, FieldDescriptor field) => message switch
        {
            InList => field.FieldNumber == InList.OptionsFieldNumber,
            IndexLookup => field.FieldNumber == IndexLookup.RangesFieldNumber,
            ScalarCall call => call.Function is FunctionId.And or FunctionId.Or,
            _ => false,
        };

        /// <summary>
        /// One list of siblings. Those that name one element of a run are the run, and are written for its
        /// new length where the first of them stood; the rest are written where they are.
        /// </summary>
        private bool Write(IList siblings, bool repeats)
        {
            Dictionary<int, List<IMessage>>? found = null;
            var named = new int[siblings.Count];
            for (var i = 0; i < siblings.Count; i++)
            {
                named[i] = -1;
                var sibling = (IMessage)siblings[i]!;
                switch (Named(sibling))
                {
                    case { Several: true }:
                        // An element of each of two runs: neither run is written on its own.
                        return false;
                    case { Run: >= 0 } one:
                        named[i] = one.Run;
                        found ??= [];
                        if (!found.TryGetValue(one.Run, out var members))
                        {
                            found[one.Run] = members = [];
                        }

                        members.Add(sibling);
                        break;
                    default:
                        if (!Write(sibling))
                        {
                            return false;
                        }

                        break;
                }
            }

            if (found is null)
            {
                return true;
            }

            if (!repeats || found.Any(f => !IsRun(f.Key, f.Value, each: 1)))
            {
                return false;
            }

            var written = new List<IMessage>(siblings.Count);
            for (var i = 0; i < siblings.Count; i++)
            {
                if (named[i] < 0)
                {
                    written.Add((IMessage)siblings[i]!);
                }
                else if (found.Remove(named[i], out var members) && !Repeat(named[i], [members[0]], written))
                {
                    return false;
                }
            }

            siblings.Clear();
            foreach (var sibling in written)
            {
                siblings.Add(sibling);
            }

            return true;
        }

        /// <summary>
        /// Whether <paramref name="members"/> are every element of <paramref name="run"/> once, in any
        /// order, <paramref name="each"/> siblings to an element, alike in everything but the element.
        /// </summary>
        private bool IsRun(int run, IReadOnlyList<IMessage> members, int each)
        {
            var length = runs.Length(run);
            if (members.Count != length * each)
            {
                return false;
            }

            var seen = new HashSet<int>(length);
            var alike = new IMessage[each];
            for (var i = 0; i < members.Count; i++)
            {
                var element = Named(members[i]).Element;
                if (i % each == 0 ? !seen.Add(element) : Named(members[i - 1]).Element != element)
                {
                    return false;
                }

                var first = AsFirst(run, members[i]);
                if (i < each)
                {
                    alike[i] = first;
                }
                else if (!alike[i % each].Equals(first))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Writes one group of siblings for each element of a run's new length.</summary>
        private bool Repeat(int run, IReadOnlyList<IMessage> group, List<IMessage> written)
        {
            for (var element = 0; element < runs.NewLength(run); element++)
            {
                _standing[run] = element;
                foreach (var member in group)
                {
                    var copy = Copy(member);
                    if (!Write(copy))
                    {
                        return false;
                    }

                    written.Add(copy);
                }
            }

            _standing.Remove(run);
            return true;
        }

        private bool Move(DynamicParam parameter)
        {
            if (parameter.BoundKey.Length > 0)
            {
                return true;
            }

            if (runs.ElementOf(parameter.Index) is not { } element)
            {
                parameter.Index = runs.Moved(parameter.Index);
                return true;
            }

            // An element outside a run is a use of one element, which no other length has a place for.
            if (!_standing.TryGetValue(element.Run, out var at))
            {
                return false;
            }

            parameter.Index = runs.Moved(element.Run, at);
            return true;
        }

        /// <summary>
        /// A database's query: its placeholders in the text, their entries in <c>parameters</c>, and the
        /// same subtree as IR.
        /// </summary>
        private bool Write(RemoteQuery query)
        {
            var text = query.QueryText;
            var marks = text.Length == 0 ? [] : KeySetQuery.Placeholders(text);
            if (text.Length > 0 && marks.Count != query.Parameters.Count)
            {
                return false;
            }

            var entries = query.Parameters.ToArray();
            var written = new List<IMessage>(entries.Length);
            var moved = new uint[entries.Length];
            var rewritten = new System.Text.StringBuilder(text.Length);
            var copied = 0;
            for (var i = 0; i < entries.Length;)
            {
                var named = Named(entries[i]);
                if (named.Several)
                {
                    return false;
                }

                if (named.Run < 0)
                {
                    if (!Write(entries[i]))
                    {
                        return false;
                    }

                    moved[i] = (uint)written.Count;
                    written.Add(entries[i++]);
                    continue;
                }

                // A run: `each` entries for an element, as a string sent to Oracle has a flag beside it.
                var each = 1;
                while (i + each < entries.Length && Named(entries[i + each]) == named)
                {
                    each++;
                }

                var length = runs.Length(named.Run) * each;
                if (i + length > entries.Length || !IsRun(named.Run, entries[i..(i + length)], each))
                {
                    return false;
                }

                if (text.Length > 0)
                {
                    if (Separators(text, marks, i, length, each) is not { } separators)
                    {
                        return false;
                    }

                    rewritten.Append(text, copied, marks[i] - copied);
                    var placeholders = runs.NewLength(named.Run) * each;
                    for (var p = 0; p < placeholders; p++)
                    {
                        rewritten.Append('?').Append(p == placeholders - 1 ? string.Empty : separators[p % each]);
                    }

                    copied = marks[i + length - 1] + 1;
                }

                if (!Repeat(named.Run, entries[i..(i + each)], written))
                {
                    return false;
                }

                i += length;
            }

            query.QueryText = rewritten.Append(text, copied, text.Length - copied).ToString();
            for (var b = 0; b < query.RenderedBounds.Count; b++)
            {
                query.RenderedBounds[b] = moved[query.RenderedBounds[b]];
            }

            query.Parameters.Clear();
            query.Parameters.AddRange(written.Cast<Expr>());
            return query.PushedPlan is null || Within(query.SourceId, () => Write(query.PushedPlan));
        }

        /// <summary>
        /// The text after each placeholder of an element, the last being the text between two elements; or
        /// null when it is not the same for all of them.
        /// </summary>
        private static string[]? Separators(string text, IReadOnlyList<int> marks, int start, int length, int each)
        {
            var separators = new string[each];
            for (var i = 0; i < length - 1; i++)
            {
                var after = text.AsSpan(marks[start + i] + 1, marks[start + i + 1] - marks[start + i] - 1);
                if (i < each)
                {
                    separators[i] = after.ToString();
                }
                else if (!after.SequenceEqual(separators[i % each]))
                {
                    return null;
                }
            }

            return separators;
        }

        private bool Within(string source, Func<bool> write)
        {
            var outer = _longest;
            _longest = maxInList(source) is > 0 and var most ? most : int.MaxValue;
            var done = write();
            _longest = outer;
            return done;
        }

        /// <summary>What one sibling names of the runs being written.</summary>
        private readonly record struct Name(int Run, int Element, bool Several)
        {
            public static readonly Name Nothing = new(-1, -1, false);
        }

        /// <summary>
        /// The one element of one run <paramref name="message"/> names. Nothing where it names none, or
        /// where every run it names stands whole inside it; several where it names one element of each of
        /// two runs.
        /// </summary>
        private Name Named(IMessage message)
        {
            Dictionary<int, int>? elements = null;
            HashSet<int>? whole = null;
            var single = Name.Nothing;
            Visit(message, parameter =>
            {
                if (parameter.BoundKey.Length > 0
                    || runs.ElementOf(parameter.Index) is not { } element
                    || _standing.ContainsKey(element.Run))
                {
                    return;
                }

                // Most siblings name one element once, which needs no table.
                if (elements is null && (single.Run < 0 || single == new Name(element.Run, element.Element, false)))
                {
                    single = new Name(element.Run, element.Element, false);
                    return;
                }

                elements ??= new Dictionary<int, int> { [single.Run] = single.Element };
                if (!elements.TryAdd(element.Run, element.Element) && elements[element.Run] != element.Element)
                {
                    (whole ??= []).Add(element.Run);
                }
            });

            if (elements is null)
            {
                return single;
            }

            var ones = elements.Where(e => whole is null || !whole.Contains(e.Key)).ToList();
            return ones.Count switch
            {
                0 => Name.Nothing,
                1 => new Name(ones[0].Key, ones[0].Value, false),
                _ => Name.Nothing with { Several = true },
            };
        }

        /// <summary>A copy of a sibling as it would be for its run's first element, to compare it by.</summary>
        private IMessage AsFirst(int run, IMessage member)
        {
            var copy = Copy(member);
            Visit(copy, parameter =>
            {
                if (parameter.BoundKey.Length == 0 && runs.ElementOf(parameter.Index) is { } element && element.Run == run)
                {
                    parameter.Index = runs.Planned(run, 0);
                }
            });
            return copy;
        }

        private static void Visit(IMessage message, Action<DynamicParam> visit)
        {
            switch (message)
            {
                case DynamicParam parameter:
                    visit(parameter);
                    return;
                case Expr { KindCase: Expr.KindOneofCase.Param } expr:
                    visit(expr.Param);
                    return;
                case Ir.Type or Literal or FieldRef or RowType:
                    return;
            }

            foreach (var field in message.Descriptor.Fields.InDeclarationOrder())
            {
                if (field.FieldType != FieldType.Message)
                {
                    continue;
                }

                switch (field.Accessor.GetValue(message))
                {
                    case IMessage inner:
                        Visit(inner, visit);
                        break;
                    case IList siblings:
                        foreach (var sibling in siblings)
                        {
                            Visit((IMessage)sibling!, visit);
                        }

                        break;
                }
            }
        }

        private static IMessage Copy(IMessage message) => message switch
        {
            Expr expr => expr.Clone(),
            IndexRange range => range.Clone(),
            _ => message.Descriptor.Parser.ParseFrom(message.ToByteString()),
        };
    }
}
