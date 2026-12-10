using System.Net;
using System.Net.Sockets;
using System.Text;
using Godswar.Server.Operations;

namespace Godswar.Server.ProtocolChecks;

// MGMT-READ (Monster curve, 25 Nov): an admin POST whose headers and body arrive together over the header cap was
// answered 431. Headers are measured against the header cap only; the body may be up to MaximumAdminBodyBytes.
internal static class ManagementHttpBodyReadChecks
{
    public static async Task RunAsync()
    {
        const int headerCap = 4096;
        var body = new string('x', 6000);
        var request = "POST /admin/board/post HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\n" +
                      $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n" + body;
        var one = await ReadOneAsync(Encoding.ASCII.GetBytes(request), headerCap);
        Check.True(one.Status == ManagementHttpReadStatus.Success, "headers and a 6 KB body in one segment are read");
        Check.Equal(6000, one.Request.Body?.Length ?? 0, "the whole body is read");

        var max = new string('y', ManagementHttpProtocol.MaximumAdminBodyBytes);
        var atCap = "POST /admin/board/post HTTP/1.1\r\nHost: 127.0.0.1\r\n" +
                    $"Content-Length: {max.Length}\r\nConnection: close\r\n\r\n" + max;
        var two = await ReadOneAsync(Encoding.ASCII.GetBytes(atCap), headerCap);
        Check.True(two.Status == ManagementHttpReadStatus.Success, "a body at the 8 KiB cap in one segment is read");

        var bigHeaders = "GET /livez HTTP/1.1\r\nHost: 127.0.0.1\r\nX-Pad: " + new string('p', headerCap) + "\r\n\r\n";
        var three = await ReadOneAsync(Encoding.ASCII.GetBytes(bigHeaders), headerCap);
        Check.True(three.Status == ManagementHttpReadStatus.HeadersTooLarge, "headers over the cap are still refused");

        var overBody = "POST /admin/board/post HTTP/1.1\r\nHost: 127.0.0.1\r\n" +
                       $"Content-Length: {ManagementHttpProtocol.MaximumAdminBodyBytes + 1}\r\nConnection: close\r\n\r\n" +
                       new string('z', ManagementHttpProtocol.MaximumAdminBodyBytes + 1);
        var four = await ReadOneAsync(Encoding.ASCII.GetBytes(overBody), headerCap);
        Check.True(four.Status != ManagementHttpReadStatus.Success, "a body over the 8 KiB cap is still refused");
    }

    private static async Task<ManagementHttpRequestReadResult> ReadOneAsync(byte[] bytes, int headerCap)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            using var server = await listener.AcceptTcpClientAsync();
            await client.GetStream().WriteAsync(bytes);          // one write: headers and body together
            await client.GetStream().FlushAsync();
            return await ManagementHttpProtocol.ReadRequestAsync(server.GetStream(), headerCap, TimeSpan.FromSeconds(2),
                CancellationToken.None);
        }
        finally
        {
            listener.Stop();
        }
    }
}
