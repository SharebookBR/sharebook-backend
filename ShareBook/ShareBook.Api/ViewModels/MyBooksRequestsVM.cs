using System;

namespace ShareBook.Api.ViewModels;

public class MyBookRequestVM
{
    public Guid RequestId { get; set; }

    public string Title { get; set; } = string.Empty;

    public string Author { get; set; } = string.Empty;

    // status da solicitação. (ex.: aguardando decisão, negado, doado)
    // apenas pra saber se ganhou ou não.
    public string Status { get; set; } = string.Empty;

    // status da doação física. Vazio para uma entrega extra, que não herda a logística do exemplar original.
    public string BookStatus { get; set; } = string.Empty;

    public string? TrackingNumber { get; set; }

    // Previsão da escolha; usada para manter a pessoa solicitante informada.
    public DateTime? ChooseDate { get; set; }

    public Guid BookId { get; set; }

    public string? Slug { get; set; }

    public string? ImageSlug { get; set; }

    public int ImageVersion { get; set; }
}
