using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Ruijie;

// Check what the .NET Framework HTTP stack actually sends. No campus server or user data.
internal static class Loopback
{
    private static void Send(Stream stream, string text)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void Serve(TcpListener listener, string origin, bool redirect)
    {
        using (var client = listener.AcceptTcpClient())
        using (var stream = client.GetStream())
        using (var reader = new StreamReader(stream, Encoding.ASCII))
        {
            client.ReceiveTimeout = 4000;
            var remote = (IPEndPoint)client.Client.RemoteEndPoint;
            if (!remote.Address.Equals(IPAddress.Loopback) || reader.ReadLine() != "POST /inspect HTTP/1.1")
                throw new InvalidDataException("Unexpected source, method or target");
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string line;
            while (!string.IsNullOrEmpty(line = reader.ReadLine()))
            {
                int colon = line.IndexOf(':');
                headers[line.Substring(0, colon)] = line.Substring(colon + 1).Trim();
            }
            if (headers.ContainsKey("Expect")) Send(stream, "HTTP/1.1 100 Continue\r\n\r\n");
            const string body = "name=a%2Bb";
            var buffer = new char[body.Length];
            if (headers["Referer"] != origin + "/eportal/index.jsp?demo=1" ||
                headers["Origin"] != origin ||
                !headers["Content-Type"].StartsWith("application/x-www-form-urlencoded") ||
                int.Parse(headers["Content-Length"]) != body.Length ||
                reader.ReadBlock(buffer, 0, body.Length) != body.Length || new string(buffer) != body)
                throw new InvalidDataException("Unexpected request headers or form");
            Send(stream, redirect
                ? "HTTP/1.1 302 Found\r\nLocation: /skip\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                : "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 20\r\n\r\n{\"result\":\"success\"}");
        }
    }

    private static int Main()
    {
        var server = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            server.Start();
            var origin = "http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port;
            foreach (bool redirect in new[] { false, true })
            {
                var incoming = Task.Run(() => Serve(server, origin, redirect));
                var response = ModNetwork.PostJson(origin + "/inspect",
                    new Dictionary<string, string> { { "name", "a+b" } },
                    ModAuthentication.BuildLoginHeaders(origin, "demo=1", ""), 4, "127.0.0.1");
                if (!incoming.Wait(5000)) throw new TimeoutException("Request never arrived");
                if (server.Pending() || (string)response["result"] != (redirect ? "error" : "success"))
                    throw new InvalidDataException("Unexpected response or additional request");
            }
            Console.WriteLine("PASS loopback POST, headers, form encoding and redirect rejection");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            server.Stop();
        }
    }
}
