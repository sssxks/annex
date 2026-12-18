using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using ProtoBuf;

namespace Annex.Core
{
    // Field numbers from sing-box daemon/started_service.proto. Skip peer groups entirely.
    static class SingBoxAddresses
    {
        [ProtoContract]
        sealed class Update
        {
            [ProtoMember(1)] public Endpoint[] Endpoints { get; set; }
        }

        [ProtoContract]
        sealed class Endpoint
        {
            [ProtoMember(1)] public string Tag { get; set; }
            [ProtoMember(2)] public string State { get; set; }
            [ProtoMember(7)] public Peer Self { get; set; }
        }

        [ProtoContract]
        sealed class Peer
        {
            [ProtoMember(2)] public string DnsName { get; set; }
            [ProtoMember(4)] public string[] Addresses { get; set; }
            [ProtoMember(5)] public bool Online { get; set; }
        }

        public static IEnumerable<ClientAddress> Read(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) yield break;
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri api) || !api.IsLoopback ||
                api.Scheme != Uri.UriSchemeHttp || api.UserInfo.Length != 0 || api.PathAndQuery != "/" || api.Fragment.Length != 0)
                throw new InvalidDataException("sing_box.api_url must be a local HTTP loopback URL.");

            // gRPC-Web server stream. Send an empty protobuf request and consume only the initial snapshot.
            var request = WebRequest.CreateHttp(new Uri(api, "/daemon.StartedService/SubscribeTailscaleStatus"));
            request.Proxy = null;
            request.AllowAutoRedirect = false;
            request.KeepAlive = false;
            request.Timeout = request.ReadWriteTimeout = 2500;
            request.Method = "POST";
            request.ContentType = "application/grpc-web+proto";
            request.ContentLength = 5;
            using (Stream body = request.GetRequestStream()) body.Write(new byte[5], 0, 5);
            Update update;
            using (var response = request.GetResponse())
            using (var reader = new BinaryReader(response.GetResponseStream())) {
                if (reader.ReadByte() != 0) throw new InvalidDataException("Expected a sing-box status message.");
                int size = IPAddress.NetworkToHostOrder(reader.ReadInt32());
                if (size < 0 || size > 4194304) throw new InvalidDataException("Invalid sing-box status length.");
                byte[] data = reader.ReadBytes(size);
                if (data.Length != size) throw new EndOfStreamException();
                using var buffer = new MemoryStream(data);
                update = Serializer.Deserialize<Update>(buffer);
            }
            foreach (Endpoint endpoint in update.Endpoints ?? Array.Empty<Endpoint>()) {
                if (endpoint.State != "Running" || endpoint.Self?.Online != true) continue;
                string label = update.Endpoints.Length > 1 ? "sing-box " + endpoint.Tag : "sing-box";
                foreach (var address in ClientAddress.Node("sing-box:" + endpoint.Tag, label, endpoint.Self.DnsName, endpoint.Self.Addresses))
                    yield return address;
            }
        }
    }
}
