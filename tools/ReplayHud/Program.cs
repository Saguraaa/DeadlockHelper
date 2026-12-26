Console.OutputEncoding = System.Text.Encoding.UTF8;
try
{
    VideoSource.Run(args);
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    Environment.ExitCode = 1;
}
