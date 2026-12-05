using System.ComponentModel;
using System.Text.Json.Serialization;

namespace ShareBook.Domain.Enums;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DonationStatus
{
    [Description("Aguardando Ação")]
    WaitingAction,

    [Description("Doado")]
    Donated,

    [Description("Não foi dessa vez")]
    Denied,

    [Description("Cancelado")]
    Canceled,

    [Description("Seleção refeita")]
    SelectionReopened,

    // Pessoa ganhadora de um exemplar adicional, sem reutilizar a logística do exemplar original.
    [Description("Doado")]
    DonatedExtra
}
