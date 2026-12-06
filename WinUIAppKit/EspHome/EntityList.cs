namespace WinUIAppKit.EspHome;

/// <summary>
/// A list of entities as Home Assistant would read it, compared by what is sent rather than by record equality (a
/// select's options are a list, which records compare by reference). Two lists are the same when every entity's
/// description, in order, is byte for byte the same, so Home Assistant has nothing new to read. No WinUI or Windows
/// calls, so the protocol harness tests it.
/// </summary>
internal sealed class EntityList
{
    private readonly IReadOnlyList<byte[]> _descriptions;

    private EntityList(IReadOnlyList<EspHomeEntity> entities)
    {
        Entities = entities;
        _descriptions = entities.Select(e => ApiMessages.Describe(e).Payload).ToList();
    }

    /// <summary>No entities.</summary>
    public static EntityList Empty { get; } = new([]);

    /// <summary>The entities, in order.</summary>
    public IReadOnlyList<EspHomeEntity> Entities { get; }

    /// <summary>Takes a copy of <paramref name="entities"/>.</summary>
    public static EntityList From(IEnumerable<EspHomeEntity> entities) => new(entities.ToList());

    /// <summary>
    /// True when a client that read this list can show <paramref name="state"/>: anything but a select state whose
    /// option isn't among that select's listed options (Home Assistant shows such a select as unknown). No option at
    /// all, and states of entities not in the list, are passed through.
    /// </summary>
    public bool Shows(EspHomeState state)
    {
        if (state is not EspHomeSelectState { Option: { } option })
        {
            return true;
        }

        var select = Entities.OfType<EspHomeSelect>().FirstOrDefault(s => s.Key == state.Key);
        return select == null || select.Options.Contains(option);
    }

    /// <summary>True when Home Assistant would read exactly the same entities from both.</summary>
    public bool SameAs(EntityList other)
    {
        if (_descriptions.Count != other._descriptions.Count)
        {
            return false;
        }

        for (int i = 0; i < _descriptions.Count; i++)
        {
            if (Entities[i].GetType() != other.Entities[i].GetType()
                || !_descriptions[i].AsSpan().SequenceEqual(other._descriptions[i]))
            {
                return false;
            }
        }

        return true;
    }
}
