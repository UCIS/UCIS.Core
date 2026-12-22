using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using UCIS.Util;

namespace UCIS.Net.HTTP {
	public class WebSocketPacketStream : PacketStream {
		PrebufferingStream baseStream;
		Boolean closed = false;
		Boolean binaryProtocol = false;
		readonly Object writeLock = new Object();

		public WebSocketPacketStream(IHTTPContext context) {
			try {
				String ConnectionHeader = context.RequestHeaders["Connection"]; //can be comma-separated list
				Boolean ConnectionUpgrade = ConnectionHeader != null && ConnectionHeader.Contains("Upgrade");
				Boolean UpgradeWebsocket = "WebSocket".Equals(context.RequestHeaders["Upgrade"], StringComparison.OrdinalIgnoreCase);
				String SecWebSocketKey = context.RequestHeaders["Sec-WebSocket-Key"];
				String SecWebSocketProtocol = context.RequestHeaders["Sec-WebSocket-Protocol"];
				String[] SecWebSocketProtocols = SecWebSocketProtocol == null ? null : SecWebSocketProtocol.Split(',');
				if (!ConnectionUpgrade || !UpgradeWebsocket) throw new InvalidOperationException("The HTTP context does not contain a WebSocket request");
				if (SecWebSocketProtocols != null) SecWebSocketProtocols = Array.ConvertAll(SecWebSocketProtocols, s => s.Trim().ToLowerInvariant());
				binaryProtocol = SecWebSocketProtocols != null && Array.IndexOf(SecWebSocketProtocols, "binary") != -1;
				if (SecWebSocketKey != null) {
					String hashedKey;
					using (SHA1 sha1 = SHA1Managed.Create()) {
						Byte[] hashable = Encoding.ASCII.GetBytes(SecWebSocketKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11");
						Byte[] hash = sha1.ComputeHash(hashable);
						hashedKey = Convert.ToBase64String(hash, Base64FormattingOptions.None);
					}
					context.Response.SendStatus(101);
					context.Response.SetResponseHeader("Connection", "Upgrade");
					context.Response.SetResponseHeader("Upgrade", "websocket");
					context.Response.SetResponseHeader("Sec-WebSocket-Accept", hashedKey);
					if (SecWebSocketProtocols != null) context.Response.SetResponseHeader("Sec-WebSocket-Protocol", binaryProtocol ? "binary" : "base64");
					Stream rawstream = context.GetDirectStream();
					baseStream = rawstream as PrebufferingStream ?? new PrebufferingStream(rawstream);
				} else {
					throw new InvalidOperationException("Unsupported WebSocket request");
				}
			} catch (Exception) {
				closed = true;
				if (baseStream != null) baseStream.Close();
				throw;
			}
		}

		public override bool CanRead { get { return !closed && baseStream.CanRead; } }
		public override bool CanSeek { get { return false; } }
		public override bool CanWrite { get { return !closed && baseStream.CanWrite; } }
		public override void Flush() { }

		public override void Close() {
			closed = true;
			base.Close();
			if (baseStream != null) baseStream.Close();
		}
		public override bool CanTimeout { get { return baseStream.CanTimeout; } }
		public override int ReadTimeout {
			get { return baseStream.ReadTimeout; }
			set { baseStream.ReadTimeout = value; }
		}
		public override int WriteTimeout {
			get { return baseStream.WriteTimeout; }
			set { baseStream.WriteTimeout = value; }
		}

		public override long Length { get { throw new NotSupportedException(); } }
		public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
		public override void SetLength(long value) { throw new NotSupportedException(); }
		public override long Position {
			get { throw new NotSupportedException(); }
			set { throw new NotSupportedException(); }
		}

		Byte[] leftOver = null;
		public override int Read(byte[] buffer, int offset, int count) {
			Byte[] packet = leftOver;
			leftOver = null;
			if (packet == null) packet = ReadPacket();
			if (packet == null) return 0;
			if (count > packet.Length) count = packet.Length;
			Buffer.BlockCopy(packet, 0, buffer, offset, count);
			if (packet.Length > count) leftOver = ArrayUtil.Slice(packet, count);
			return count;
		}
		/// <summary>Reads a complete message, without conversion</summary>
		/// <param name="isText">True for a text message, false for a binary message</param>
		/// <returns>The payload of the message, or null when the connection was closed</returns>
		public Byte[] ReadRawMessage(out Boolean isText) {
			if (closed) throw new ObjectDisposedException("WebSocketPacketStream");
			if (leftOver != null) throw new InvalidOperationException("There is remaining data from a partial read");
			Byte[] multipartbuffer = null;
			int multipartopcode = -1;
			while (true) {
				int flags = baseStream.ReadByte();
				if (flags == -1) throw new EndOfStreamException();
				UInt64 pllen = (byte)baseStream.ReadByte();
				Boolean masked = (pllen & 128) != 0;
				pllen &= 127;
				if (pllen == 126) {
					pllen = (uint)baseStream.ReadByte() << 8;
					pllen |= (uint)baseStream.ReadByte();
				} else if (pllen == 127) {
					pllen = (ulong)baseStream.ReadByte() << 56;
					pllen |= (ulong)baseStream.ReadByte() << 48;
					pllen |= (ulong)baseStream.ReadByte() << 40;
					pllen |= (ulong)baseStream.ReadByte() << 32;
					pllen |= (uint)baseStream.ReadByte() << 24;
					pllen |= (uint)baseStream.ReadByte() << 16;
					pllen |= (uint)baseStream.ReadByte() << 8;
					pllen |= (uint)baseStream.ReadByte();
				}
				Byte[] mask = new Byte[4];
				if (masked) baseStream.ReadAll(mask, 0, mask.Length);
				//Console.WriteLine("Read flags={0} masked={1} mask={2} len={3}", flags, masked, mask, pllen);
				Byte[] payload = new Byte[pllen]; // + (4 - (pllen % 4))];
				baseStream.ReadAll(payload, 0, (int)pllen);
				if (masked) for (int i = 0; i < (int)pllen; i++) payload[i] ^= mask[i % 4];
				int opcode = flags & 0x0f;
				Boolean fin = (flags & 0x80) != 0;
				if (opcode == 0) {
					//Console.WriteLine("WebSocket received continuation frame type {0}!", multipartopcode);
					Array.Resize(ref multipartbuffer, multipartbuffer.Length + payload.Length);
					payload.CopyTo(multipartbuffer, multipartbuffer.Length - payload.Length);
					opcode = -1;
					if (fin) {
						payload = multipartbuffer;
						opcode = multipartopcode;
						multipartbuffer = null;
					}
				} else if (!fin) {
					//Console.WriteLine("WebSocket received non-fin frame type {0}!", opcode);
					multipartbuffer = payload;
					multipartopcode = opcode;
					opcode = -1;
				}
				if (opcode == -1) {
				} else if (opcode == 0) {
					throw new NotSupportedException("WebSocket opcode 0 is not supported");
				} else if (opcode == 1) {
					isText = true;
					return payload;
				} else if (opcode == 2) {
					isText = false;
					return payload;
				} else if (opcode == 8) {
					isText = false;
					return null; //end of stream
				} else if (opcode == 9) {
					//Console.WriteLine("WebSocket PING");
					WriteProtocol13Frame(10, payload, 0, (int)pllen);
				} else if (opcode == 10) { //PONG
				} else {
					//Console.WriteLine("WebSocket UNKNOWN OPCODE {0}", opcode);
				}
			}
		}
		public override byte[] ReadPacket() {
			Boolean isText;
			Byte[] payload = ReadRawMessage(out isText);
			if (payload == null) return null;
			return isText ? Convert.FromBase64String(Encoding.UTF8.GetString(payload)) : payload;
		}
		public override void Write(byte[] buffer, int offset, int count) {
			if (!binaryProtocol) {
				String encoded = Convert.ToBase64String(buffer, offset, count, Base64FormattingOptions.None);
				buffer = Encoding.ASCII.GetBytes(encoded);
				offset = 0;
				count = buffer.Length;
			}
			WriteRawMessage(buffer, offset, count, !binaryProtocol);
		}
		/// <summary>Writes a message, without conversion</summary>
		/// <param name="isText">True to send a text message (the data must be UTF-8), false to send a binary message</param>
		public void WriteRawMessage(Byte[] buffer, int offset, int count, Boolean isText) {
			if (closed) throw new ObjectDisposedException("WebSocketPacketStream");
			WriteProtocol13Frame(isText ? (Byte)0x1 : (Byte)0x2, buffer, offset, count);
		}
		private void WriteProtocol13Frame(Byte opcode, Byte[] buffer, int offset, int count) {
			int pllen = count;
			int hlen = 2;
			if (pllen > 0xffff) hlen += 8;
			else if (pllen > 125) hlen += 2;
			Byte[] wbuf = new Byte[count + hlen];
			wbuf[0] = (Byte)(opcode | 0x80);
			if (pllen > 0xffff) {
				wbuf[1] = 127;
				wbuf[2] = 0;
				wbuf[3] = 0;
				wbuf[4] = 0;
				wbuf[5] = 0;
				wbuf[6] = (Byte)(pllen >> 24);
				wbuf[7] = (Byte)(pllen >> 16);
				wbuf[8] = (Byte)(pllen >> 8);
				wbuf[9] = (Byte)(pllen >> 0);
			} else if (pllen > 125) {
				wbuf[1] = 126;
				wbuf[2] = (Byte)(pllen >> 8);
				wbuf[3] = (Byte)(pllen >> 0);
			} else {
				wbuf[1] = (Byte)pllen;
			}
			Buffer.BlockCopy(buffer, offset, wbuf, hlen, count);
			// Frames can be written from several threads (including the pong from the reading thread); they must not interleave
			lock (writeLock) baseStream.Write(wbuf, 0, wbuf.Length);
		}

		public String ReadTextMessage() {
			Boolean isText;
			Byte[] payload = ReadRawMessage(out isText);
			return payload == null ? null : Encoding.UTF8.GetString(payload);
		}
		public void WriteTextMessage(String message) {
			Byte[] packet = Encoding.UTF8.GetBytes(message);
			WriteRawMessage(packet, 0, packet.Length, true);
		}

		class AsyncResult : AsyncResultBase {
			public Byte[] Buffer { get; private set; }
			public Boolean IsText { get; private set; }
			public ArraySegment<Byte> ToBuffer;
			public AsyncResult(AsyncCallback callback, Object state) : base(callback, state) { }
			public void SetCompleted(Boolean synchronously, Byte[] buffer, Boolean isText, Exception error) {
				this.Buffer = buffer;
				this.IsText = isText;
				base.SetCompleted(synchronously, error);
			}
			public new void WaitForCompletion() {
				base.WaitForCompletion();
				ThrowError();
			}
		}
		private void AsyncReadReady(IAsyncResult ar) {
			AsyncResult myar = (AsyncResult)ar.AsyncState;
			try {
				baseStream.EndPrebuffering(ar);
				Boolean isText;
				Byte[] payload = ReadRawMessage(out isText);
				myar.SetCompleted(ar.CompletedSynchronously, payload, isText, null);
			} catch (Exception ex) {
				myar.SetCompleted(ar.CompletedSynchronously, null, false, ex);
			}
		}
		public override IAsyncResult BeginReadPacket(AsyncCallback callback, object state) {
			if (leftOver != null) throw new InvalidOperationException("There is remaining data from a partial read");
			AsyncResult ar = new AsyncResult(callback, state);
			baseStream.BeginPrebuffering(AsyncReadReady, ar);
			return ar;
		}
		public override byte[] EndReadPacket(IAsyncResult asyncResult) {
			AsyncResult ar = (AsyncResult)asyncResult;
			if (ar.Buffer == null) return null;
			return ar.IsText ? Convert.FromBase64String(Encoding.UTF8.GetString(ar.Buffer)) : ar.Buffer;
		}
		public IAsyncResult BeginReadRawMessage(AsyncCallback callback, object state) {
			return BeginReadPacket(callback, state);
		}
		/// <summary>Completes the read of a message, without conversion</summary>
		/// <param name="isText">True for a text message, false for a binary message</param>
		/// <returns>The payload of the message, or null when the connection was closed</returns>
		public Byte[] EndReadRawMessage(IAsyncResult asyncResult, out Boolean isText) {
			AsyncResult ar = (AsyncResult)asyncResult;
			ar.WaitForCompletion();
			isText = ar.IsText;
			return ar.Buffer;
		}
		public IAsyncResult BeginReadTextMessage(AsyncCallback callback, object state) {
			return BeginReadPacket(callback, state);
		}
		public String EndReadTextMessage(IAsyncResult asyncResult) {
			AsyncResult ar = (AsyncResult)asyncResult;
			return ar.Buffer == null ? null : Encoding.UTF8.GetString(ar.Buffer);
		}

		public override IAsyncResult BeginRead(byte[] buffer, int offset, int count, AsyncCallback callback, object state) {
			AsyncResult ar = new AsyncResult(callback, state);
			ar.ToBuffer = new ArraySegment<byte>(buffer, offset, count);
			Byte[] packet = Interlocked.Exchange(ref leftOver, null);
			if (packet != null) {
				ar.SetCompleted(true, packet, false, null);
			} else {
				baseStream.BeginPrebuffering(AsyncReadReady, ar);
			}
			return ar;
		}
		public override int EndRead(IAsyncResult asyncResult) {
			AsyncResult ar = (AsyncResult)asyncResult;
			Byte[] packet = EndReadPacket(asyncResult);
			if (packet == null) return 0;
			int count = ar.ToBuffer.Count;
			if (count > packet.Length) count = packet.Length;
			Buffer.BlockCopy(packet, 0, ar.ToBuffer.Array, ar.ToBuffer.Offset, count);
			if (packet.Length > count) leftOver = ArrayUtil.Slice(packet, count);
			return count;
		}
	}
}
