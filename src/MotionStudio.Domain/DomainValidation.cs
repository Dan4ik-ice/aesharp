namespace MotionStudio.Domain;

public sealed class DomainValidationException : ArgumentException
{
    public DomainValidationException(string message, string? paramName = null)
        : base(message, paramName)
    {
    }
}

public static class DomainValidation
{
    public const int MinCompositionDimension = 1;
    public const int MaxCompositionDimension = 16384;
    public const double MinFrameRate = 1.0;
    public const double MaxFrameRate = 240.0;

    public static string RequireNonEmptyName(string? name, string paramName)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new DomainValidationException("Name cannot be empty or whitespace.", paramName);
        }

        return name.Trim();
    }

    public static double RequireFinite(double value, string paramName)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new DomainValidationException($"{paramName} must be a finite number.", paramName);
        }

        return value;
    }

    public static double ValidateOpacity(double opacity)
    {
        RequireFinite(opacity, nameof(opacity));
        return Math.Clamp(opacity, 0.0, 100.0);
    }

    public static int ValidateDimension(int value, string paramName)
    {
        if (value < MinCompositionDimension || value > MaxCompositionDimension)
        {
            throw new DomainValidationException(
                $"{paramName} must be between {MinCompositionDimension} and {MaxCompositionDimension}.",
                paramName);
        }

        return value;
    }

    public static double ValidateFrameRate(double frameRate)
    {
        RequireFinite(frameRate, nameof(frameRate));
        if (frameRate < MinFrameRate || frameRate > MaxFrameRate)
        {
            throw new DomainValidationException(
                $"Frame rate must be between {MinFrameRate} and {MaxFrameRate} fps.",
                nameof(frameRate));
        }

        return frameRate;
    }

    public static TimeSpan ValidatePositiveDuration(TimeSpan duration, string paramName)
    {
        if (duration <= TimeSpan.Zero)
        {
            throw new DomainValidationException($"{paramName} must be greater than zero.", paramName);
        }

        return duration;
    }

    public static TimeSpan ValidateNonNegativeTime(TimeSpan time, string paramName)
    {
        if (time < TimeSpan.Zero)
        {
            throw new DomainValidationException($"{paramName} cannot be negative.", paramName);
        }

        return time;
    }
}
