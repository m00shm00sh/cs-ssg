namespace CsSsg.Src.Slices.ViewModels;

/// <summary>
/// Common revision row data for the shared manage-page revision partial.
/// </summary>
public abstract record RevisionViewBase(string LinkAtRevision)
{
    public abstract string Label1 { get; }

    public abstract string Value1 { get; }

    public abstract string Label2 { get; }

    public abstract string Value2 { get; }
}
