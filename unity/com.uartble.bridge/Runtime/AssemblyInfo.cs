using System.Runtime.CompilerServices;

// The JSON reader, control-message builders and transports are implementation
// detail, but they are exactly the parts worth unit testing.
[assembly: InternalsVisibleTo("UartBle.Bridge.Tests")]
