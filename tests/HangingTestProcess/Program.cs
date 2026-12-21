using System.Threading;
using System.Threading.Tasks;

// Stand-in for a wkhtmltopdf call that never returns - lets ProcessPdfConversionRunnerTests prove the
// "wait, then kill" mechanics without depending on the real native library hanging on demand.
await Task.Delay(Timeout.Infinite);
