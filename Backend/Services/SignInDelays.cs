namespace Backend.Services;

// The wait after wrong passwords or codes at sign-in, in a row: none for the first FreeAttempts, then
// FirstSeconds, doubling with each further one up to MaxSeconds. With no failure for ResetHours the
// count starts over. Settings are SignInDelay:*; the defaults give 30 s after the 5th, then 1, 2, 4
// and 8 minutes, and 15 minutes from the 10th on.
public readonly record struct SignInDelays(int FreeAttempts, int FirstSeconds, int MaxSeconds, int ResetHours)
{
    public static SignInDelays From(IConfiguration config) => new(
        config.GetValue("SignInDelay:FreeAttempts", 4),
        config.GetValue("SignInDelay:FirstSeconds", 30),
        config.GetValue("SignInDelay:MaxSeconds", 900),
        config.GetValue("SignInDelay:ResetHours", 24));

    public static void Validate(IConfiguration config)
    {
        var delays = From(config);
        Check("FreeAttempts", delays.FreeAttempts, 1, 100);
        Check("FirstSeconds", delays.FirstSeconds, 1, 86_400);
        // A wait that never ends would let anyone lock an account for good
        Check("MaxSeconds", delays.MaxSeconds, delays.FirstSeconds, 86_400);
        // The count has to outlast the longest wait
        Check("ResetHours", delays.ResetHours, (delays.MaxSeconds + 3599) / 3600, 8760);

        static void Check(string name, int value, int least, int most)
        {
            if (value < least || value > most)
                throw new InvalidOperationException(
                    $"SignInDelay:{name} must be a whole number from {least} to {most}, but it is {value}.");
        }
    }

    public TimeSpan ResetAfter => TimeSpan.FromHours(ResetHours);

    // The wait that starts with the attempt that makes this many
    public TimeSpan After(int attempts) => attempts <= FreeAttempts
        ? TimeSpan.Zero
        : TimeSpan.FromSeconds(Math.Min(MaxSeconds, FirstSeconds * Math.Pow(2, attempts - FreeAttempts - 1)));
}
