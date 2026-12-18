namespace QuantityTracker.Core.Models;

/// <summary>A user-facing validation failure (duplicate ID, operator already assigned, ...).</summary>
public class DomainValidationException(string message) : Exception(message);

/// <summary>A submission that is valid as input but cannot be attributed (no operator, retired device...). Not retryable.</summary>
public class SubmissionRejectedException(string message) : Exception(message);
