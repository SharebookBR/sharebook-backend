using System.Collections.Generic;

namespace ShareBook.Api.ViewModels;

public class MyEbookDownloadsSummaryVM
{
    public int BooksDownloaded { get; set; }

    public List<MyDownloadedEbookVM> Items { get; set; } = new();
}
