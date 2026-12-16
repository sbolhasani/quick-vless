using Google.Protobuf;
using Xray.Common.Geodata;

namespace API.Tests;

internal static class GeoDataFixture
{
    public static byte[] Site(string domain = "old.invalid", string code = "SPIKE") =>
        new GeoSiteList
        {
            Entry = { new GeoSite { Code = code, Domain = { new Domain { Type = Domain.Types.Type.Full, Value = domain } } } }
        }.ToByteArray();

    public static byte[] Ip(byte last = 10, string code = "SPIKE") =>
        new GeoIPList
        {
            Entry = { new GeoIP { Code = code, Cidr = { new CIDR { Ip = ByteString.CopyFrom(192, 0, 2, last), Prefix = 32 } } } }
        }.ToByteArray();
}
