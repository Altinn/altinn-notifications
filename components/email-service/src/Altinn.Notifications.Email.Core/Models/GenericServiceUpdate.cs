namespace Altinn.Notifications.Email.Core.Models;

/// <summary>
/// A class representing a generic service update
/// </summary>
public class GenericServiceUpdate
{
    /// <summary>
    /// The source of the service update
    /// </summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>
    /// The schema of the service update data
    /// </summary>
    public AltinnServiceUpdateSchema Schema { get; set; }

    /// <summary>
    /// The data of the service update as a json serialized string
    /// </summary>
    public string Data { get; set; } = string.Empty;
}
