namespace LegendaryExplorer.SharedUI.Interfaces;

/// <summary>
/// Marks a persistent tool window whose owner handles its shutdown. Calling Close on the
/// window itself normally just hides it so it can be shown again with its state intact.
/// </summary>
internal interface ICloseWithOwner
{
}
