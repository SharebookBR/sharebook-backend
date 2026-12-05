namespace ShareBook.Domain.Enums;

public static class DonationStatusExtensions
{
    public static bool IsWinner(this DonationStatus status)
        => status is DonationStatus.Donated or DonationStatus.DonatedExtra;
}
