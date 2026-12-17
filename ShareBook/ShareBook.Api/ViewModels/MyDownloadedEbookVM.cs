using System;

namespace ShareBook.Api.ViewModels;

public class MyDownloadedEbookVM
{
    public Guid Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public string Author { get; set; } = string.Empty;

    public string? Slug { get; set; }

    public string? ImageSlug { get; set; }

    public int ImageVersion { get; set; }
}
