using OiGame.Sdk;

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: OiGame.SdkCheck <absolute publish directory>");
    return 2;
}
try
{
    using var file = SdkCatalog.OpenPawnIoInstaller(args[0]);
    Console.WriteLine("Verified standalone PawnIO installer. No installer or hardware API was started.");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
