using ShareBook.Domain;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ShareBook.Service;

public interface IPrintedBooksDigestEmailFactory
{
    Task<PrintedBooksDigestEmail> CreateAsync(User user, IReadOnlyCollection<Book> books);
}

public sealed record PrintedBooksDigestEmail(string Subject, string BodyHtml, int DisplayedBooksCount, int AdditionalBooksCount);
