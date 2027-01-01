namespace Backend.Services;

// The database couldn't be asked whether a request's access token is still good. Answered with 503,
// not 401: the token may be fine, and a 401 would send the client to refresh or sign out.
public sealed class DatabaseUnavailableException(Exception inner) : Exception("The database is unavailable.", inner);
