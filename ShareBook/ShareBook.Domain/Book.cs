using ShareBook.Domain.Common;
using ShareBook.Domain.Enums;
using ShareBook.Helper;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;

namespace ShareBook.Domain;

public class Book : BaseEntity
{
    public string Title { get; set; } = string.Empty;

    public string Author { get; set; } = string.Empty;

    public string? Slug { get; set; }

    public byte[]? ImageBytes { get; set; }

    public string? ImageSlug { get; set; }

    public int ImageVersion { get; set; } = 1;

    public FreightOption? FreightOption { get; set; }

    public Guid? UserId { get; set; }

    [ForeignKey("UserId")]
    public User? User { get; set; } // Doador.

    // Anotações internas da administração (histórico datado, uma linha por comentário).
    public string? AdminNotes { get; set; }

    public Guid CategoryId { get; set; }

    public Category Category { get; set; } = null!;

    public virtual ICollection<BookUser> BookUsers { get; set; } = new List<BookUser>();

    public virtual ICollection<BookTag> BookTags { get; set; } = new List<BookTag>();

    public string? ImageUrl { get; set; }

    public string? ThumbnailUrl { get; set; }

    public string? ImageName { get; set; }

    public DateTime? ChooseDate { get; set; }

    /// <summary>Data (fuso de São Paulo) em que um livro Scheduled passa a Available. Só preenchida enquanto agendado.</summary>
    public DateOnly? ReleaseDate { get; set; }

    public string? Synopsis { get; set; }

    public string? TrackingNumber { get; set; }

    public BookStatus Status { get; set; }

    public DateTime? ApprovedAt { get; set; }

    public BookType Type { get; set; } = BookType.Printed;

    // Null means that the global SharebookSettings:MaxRequestsPerBook applies.
    public int? MaxRequestsOverride { get; set; }

    public string? EBookPdfPath { get; set; }

    public int DownloadCount { get; set; } = 0;

    [NotMapped]
    public byte[]? PdfBytes { get; set; }

    /// <summary>Preenchido nas listagens de doações com o total de avisos pedidos para o livro.</summary>
    [NotMapped]
    public int ReleaseInterestCount { get; set; }

    public Book()
    {
        Status = BookStatus.WaitingApproval;
    }

    public string WinnerName()
    {
        var winners = WinnerUsers().ToList();
        return winners.Count switch
        {
            0 => "",
            1 => winners[0].Name,
            _ => $"{winners.Count} pessoas ganhadoras"
        };
    }

    public User? WinnerUser()
        => WinnerUsers().FirstOrDefault();

    public IEnumerable<User> WinnerUsers()
        => BookUsers?.Where(x => x.Status == DonationStatus.Donated)
            .Select(x => x.User)
            .Where(x => x != null)
            .ToList() ?? Enumerable.Empty<User>();

    public int WinnerCount()
        => BookUsers?.Count(x => x.Status == DonationStatus.Donated) ?? 0;

    public int TotalInterested()
    {
        return BookUsers?.Count ?? 0;
    }

    public int DaysInShowcase()
    {
        TimeSpan diff = DateTime.UtcNow - (this.CreationDate ?? DateTime.UtcNow);
        return diff.Days;
    }

    public int DaysLate()
    {
        if (Status != BookStatus.AwaitingDonorDecision) return 0;

        if (ChooseDate >= DateTime.Today) return 0;

        TimeSpan diff = DateTime.Today - (ChooseDate ?? DateTime.Today);
        return diff.Days;
    }

    public bool MayChooseWinner()
    {
        return Status == BookStatus.AwaitingDonorDecision;
    }

    public bool HasPdfToUpload()
    {
        return Type == BookType.Eletronic
            && PdfBytes != null
            && PdfBytes.Length > 0;
    }

    public bool IsEbook()
    {
        return Type == BookType.Eletronic;
    }

    public string GetPdfFileName()
    {
        return $"{Slug}.pdf";
    }



}
