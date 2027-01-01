using ShareBook.Helper.Extensions;
using ShareBook.Helper.Image;
using ImageMagick;
using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace ShareBook.Test.Unit.Helpers;

public class HelperTests
{
    [Fact]
    public void GenerateSlugValid()
    {
        var phrase = "Harry Potter and the Philosopher's Stone";

        var actual = phrase.GenerateSlug();
        var expected = "harry-potter-and-the-philosophers-stone";

        Assert.Equal(actual, expected);
    }

    [Fact]
    public void GenerateSlugInvalid()
    {
        var phrase = "Harry Potter and the Philosopher's Stone";

        var actual = phrase.GenerateSlug();
        var expected = "Harry-potter-and-thE-philosophers-stone";

        Assert.NotEqual(actual, expected);
    }

    [Fact]
    public void NextAvailableCopySlug_ShouldKeepCleanBaseWhenAvailable()
    {
        var baseSlug = "o-pequeno-principe";

        var actual = baseSlug.NextAvailableCopySlug(Array.Empty<string>());

        Assert.Equal("o-pequeno-principe", actual);
    }

    [Fact]
    public void NextAvailableCopySlug_ShouldUseFirstFreeCopyNumber()
    {
        var baseSlug = "o-pequeno-principe";
        var existingSlugs = new[]
        {
            baseSlug,
            $"{baseSlug}_copy1",
            $"{baseSlug}_copy3",
            $"{baseSlug}-edicao-especial"
        };

        var actual = baseSlug.NextAvailableCopySlug(existingSlugs);

        Assert.Equal("o-pequeno-principe_copy2", actual);
    }

    [Theory]
    [InlineData("RAFFAELLO DAMGAARD NEVES", "Raffaello")]
    [InlineData("  maria   da silva ", "Maria")]
    [InlineData("ANA-MARIA SOUZA", "Ana-Maria")]
    [InlineData("Élida", "Élida")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void ToFirstName_ShouldReturnCapitalizedFirstName(string? fullName, string expected)
    {
        Assert.Equal(expected, fullName.ToFirstName());
    }

    [Theory]
    [InlineData("  Ação__em C# -- 2026! ", "acao em csharp 2026")]
    [InlineData("Odisséia", "odisseia")]
    [InlineData("caverna   de   sangue", "caverna de sangue")]
    [InlineData("C++ / F# / .NET", "cplusplus fsharp dotnet")]
    [InlineData(null, "")]
    public void ToNormalizedSearchText_ShouldPrepareSafePrefixQuery(string input, string expected)
    {
        Assert.Equal(expected, input.ToNormalizedSearchText());
    }

    [Fact]
    public void FormatImageValid()
    {

        var imageName = "image-name.png";

        var title = "Harry Potter and the Philosopher's Stone";

        var expected = "harry-potter-and-the-philosophers-stone.png";

        var actual = ImageHelper.FormatImageName(imageName, title.GenerateSlug());

        Assert.Equal(actual, expected);
    }

    [Fact]
    public void ImageUrlValid()
    {
        var expected = @"http://dev.sharebook.com.br/Images/Books/image.jpg";
        var actual = ImageHelper.GenerateImageUrl("image.jpg", "wwwroot/Images/Books", "http://dev.sharebook.com.br");

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("o-mar-de-monstros.png", "o-mar-de-monstros.webp")]
    [InlineData("uma-capa.jpeg", "uma-capa.webp")]
    public void ThumbnailNameUsesBookSlug(string imageName, string expected)
    {
        var actual = ImageHelper.FormatThumbnailName(imageName);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void BookThumbnailPreservesAspectRatioAndUsesWebp()
    {
        using var source = new MagickImage(MagickColors.CornflowerBlue, (uint)800, (uint)1000);
        using var sourceStream = new MemoryStream();
        source.Write(sourceStream, MagickFormat.Png);

        var result = ImageHelper.CreateBookThumbnail(sourceStream.ToArray());

        using var thumbnail = new MagickImage(result);
        Assert.Equal(360u, thumbnail.Width);
        Assert.Equal(450u, thumbnail.Height);
        Assert.Equal(MagickFormat.WebP, thumbnail.Format);
    }

    [Fact]
    public void BookThumbnailDoesNotUpscaleSmallCover()
    {
        using var source = new MagickImage(MagickColors.CornflowerBlue, (uint)120, (uint)180);
        using var sourceStream = new MemoryStream();
        source.Write(sourceStream, MagickFormat.Png);

        var result = ImageHelper.CreateBookThumbnail(sourceStream.ToArray());

        using var thumbnail = new MagickImage(result);
        Assert.Equal(120u, thumbnail.Width);
        Assert.Equal(180u, thumbnail.Height);
    }

    [Fact]
    public void ImageValidationRejectsCorruptJpegAndNonRasterInput()
    {
        Assert.False(ImageHelper.IsValidImage([0xff, 0xd8, 0xff, 0x00]));
        Assert.False(ImageHelper.IsValidImage("<svg/>"u8.ToArray()));
    }

    [Fact]
    public void ImageValidationRejectsDimensionsOverLimit()
    {
        using var oversized = new MagickImage(MagickColors.White, 8193u, 1u);
        var bytes = oversized.ToByteArray(MagickFormat.Png);

        Assert.False(ImageHelper.IsValidImage(bytes));
        Assert.Throws<ArgumentException>(() => ImageHelper.CreateBookThumbnail(bytes));
    }

    [Fact]
    public void IncrementalIsValidCopy1()
    {
        var phrase = "Harry-potter-and-thE-philosophers-stone";
        var expected = "Harry-potter-and-thE-philosophers-stone_copy1";
        var actual = phrase.AddIncremental();

        Assert.Equal(expected, actual);
    }


    [Fact]
    public void IncrementalIsValidCopy2()
    {
        var phrase = "Harry-potter-and-thE-philosophers-stone_copy1";
        var expected = "Harry-potter-and-thE-philosophers-stone_copy2";
        var actual = phrase.AddIncremental();

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void IncrementalIsValidCopy11002()
    {
        var phrase = "Harry-potter-and-thE-philosophers-stone_copy11001";
        var expected = "Harry-potter-and-thE-philosophers-stone_copy11002";
        var actual = phrase.AddIncremental();

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void IncrementalIsValidCopy100()
    {
        var phrase = "Harry-potter-and-thE-philosophers-stone_copy99";
        var expected = "Harry-potter-and-thE-philosophers-stone_copy100";
        var actual = phrase.AddIncremental();

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ClientVersionValidation()
    {
        var minVersion = "v0.3.1";

        bool result = Helper.ClientVersionValidation.IsValidVersion("v1.2.3", minVersion);
        Assert.True(result);

        result = Helper.ClientVersionValidation.IsValidVersion("v1.0.0", minVersion);
        Assert.True(result);

        result = Helper.ClientVersionValidation.IsValidVersion("v0.4.0", minVersion);
        Assert.True(result);

        result = Helper.ClientVersionValidation.IsValidVersion("v0.3.2", minVersion);
        Assert.True(result);

        result = Helper.ClientVersionValidation.IsValidVersion("v0.3.1", minVersion);
        Assert.True(result);

        result = Helper.ClientVersionValidation.IsValidVersion("v0.3.10", minVersion);
        Assert.True(result);

        result = Helper.ClientVersionValidation.IsValidVersion("v0.3", minVersion);
        Assert.False(result);

        result = Helper.ClientVersionValidation.IsValidVersion("v0.3.0", minVersion);
        Assert.False(result);

        result = Helper.ClientVersionValidation.IsValidVersion("", minVersion);
        Assert.False(result);

        result = Helper.ClientVersionValidation.IsValidVersion("aaa", minVersion);
        Assert.False(result);

        result = Helper.ClientVersionValidation.IsValidVersion("0.3.1", minVersion);
        Assert.False(result);

        result = Helper.ClientVersionValidation.IsValidVersion("v0x3x1", minVersion);
        Assert.False(result);

        result = Helper.ClientVersionValidation.IsValidVersion("v0.20.0", minVersion);
        Assert.True(result);

    }

    [Fact]
    public void ImageResize()
    {
        var imageBytes = CreateSamplePngBytes(200, 100);

        var result = ImageHelper.ResizeImage(imageBytes, 50);

        Assert.Equal(typeof(byte[]), result.GetType());
        using var resized = new MagickImage(result);
        Assert.Equal(100u, resized.Width);
        Assert.Equal(50u, resized.Height);
    }

    // Gera um PNG pequeno em memória em vez de baixar uma imagem real de um domínio
    // de terceiro (images.sympla.com.br) — o teste depende só do ImageHelper.ResizeImage,
    // não de rede disponível nem daquele arquivo específico continuar existindo.
    private static byte[] CreateSamplePngBytes(int width, int height)
    {
        using var image = new MagickImage(MagickColors.White, (uint)width, (uint)height);
        using var memoryStream = new MemoryStream();
        image.Write(memoryStream, MagickFormat.Png);
        return memoryStream.ToArray();
    }
}
