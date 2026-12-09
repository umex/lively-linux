using System;

namespace lively.Models.LivelyControls
{
    /// <summary>
    /// A LivelyProperties.json file that cannot be read, or a value a control does not accept.
    /// </summary>
    [Serializable]
    public class LivelyPropertyException : Exception
    {
        public LivelyPropertyException(string message) : base(message) { }

        public LivelyPropertyException(string message, Exception innerException) : base(message, innerException) { }
    }
}
