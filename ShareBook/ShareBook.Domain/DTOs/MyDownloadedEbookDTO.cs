using System;

namespace ShareBook.Domain.DTOs;

public class MyDownloadedEbookDTO
{
    public Guid Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public string Author { get; set; } = string.Empty;

    public string? Slug { get; set; }

    public string? ImageSlug { get; set; }

    public int ImageVersion { get; set; }
}
