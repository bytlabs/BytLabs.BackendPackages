namespace BytLabs.Infrastructure.Exceptions
{
    /// <summary>
    /// Thrown when a data source cannot be reached: no connection could be made, or not in time. Nothing is wrong
    /// with the request itself, so trying it again later can succeed.
    /// </summary>
    /// <remarks>
    /// The inner exception says why. Its message can name the data source's user or account, so do not show it to
    /// callers of a service.
    /// </remarks>
    public class DataSourceUnavailableException : InfrastructureException
    {
        /// <summary>
        /// Initializes a new instance of the DataSourceUnavailableException class with a specified error message.
        /// </summary>
        /// <param name="message">The message that describes the error.</param>
        public DataSourceUnavailableException(string message) : base(message)
        {

        }

        /// <summary>
        /// Initializes a new instance of the DataSourceUnavailableException class with a specified error message and the exception that caused it.
        /// </summary>
        /// <param name="message">The message that describes the error.</param>
        /// <param name="innerException">The exception that is the cause of this one.</param>
        public DataSourceUnavailableException(string message, Exception innerException) : base(message, innerException)
        {

        }
    }
}
