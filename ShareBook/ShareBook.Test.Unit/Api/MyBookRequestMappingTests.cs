using AutoMapper;
using Microsoft.Extensions.Logging.Abstractions;
using ShareBook.Api.AutoMapper;
using ShareBook.Api.ViewModels;
using ShareBook.Domain;
using ShareBook.Domain.Enums;
using System;
using Xunit;

namespace ShareBook.Test.Unit.Api;

public class MyBookRequestMappingTests
{
    private readonly IMapper _mapper;

    public MyBookRequestMappingTests()
    {
        var configuration = new MapperConfiguration(options => options.AddProfile<DomainToViewModelMappingProfile>(), NullLoggerFactory.Instance);
        _mapper = configuration.CreateMapper();
    }

    [Fact]
    public void ExtraWinnerDoesNotReceiveOriginalDeliveryLogistics()
    {
        var request = new BookUser
        {
            Book = new Book
            {
                Title = "Livro compartilhado",
                Status = BookStatus.Received,
                TrackingNumber = "private-tracking-code",
                ImageSlug = "livro-compartilhado.jpg",
                ImageVersion = 3
            }
        };
        request.UpdateBookUser(DonationStatus.DonatedExtra, "Entrega comunitária");

        var result = _mapper.Map<MyBookRequestVM>(request);

        Assert.Equal(DonationStatus.DonatedExtra.ToString(), result.Status);
        Assert.Equal(string.Empty, result.BookStatus);
        Assert.Null(result.TrackingNumber);
        Assert.Equal("livro-compartilhado.jpg", result.ImageSlug);
        Assert.Equal(3, result.ImageVersion);
    }

    [Fact]
    public void MyRequestIncludesBookChooseDate()
    {
        var chooseDate = new DateTime(2027, 1, 15);
        var request = new BookUser
        {
            Book = new Book { ChooseDate = chooseDate }
        };

        var result = _mapper.Map<MyBookRequestVM>(request);

        Assert.Equal(chooseDate, result.ChooseDate);
    }
}
