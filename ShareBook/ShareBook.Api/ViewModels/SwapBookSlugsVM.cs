using System;

namespace ShareBook.Api.ViewModels;

public class SwapBookSlugsVM
{
    public Guid FirstBookId { get; set; }

    public Guid SecondBookId { get; set; }

    /// <summary>Fallback explícito para registros legados que não respondem à busca administrativa por ID.</summary>
    public string? FirstSlug { get; set; }

    /// <summary>Fallback explícito para registros legados que não respondem à busca administrativa por ID.</summary>
    public string? SecondSlug { get; set; }
}
