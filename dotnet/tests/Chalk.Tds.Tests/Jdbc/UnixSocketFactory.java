import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.net.SocketAddress;
import java.net.SocketException;
import java.net.SocketTimeoutException;
import java.net.StandardProtocolFamily;
import java.net.UnixDomainSocketAddress;
import java.nio.ByteBuffer;
import java.nio.channels.SelectionKey;
import java.nio.channels.Selector;
import java.nio.channels.SocketChannel;
import java.util.concurrent.locks.ReentrantLock;
import javax.net.SocketFactory;

/**
 * Makes sockets that connect to a Unix socket, whatever address they are asked for, with nothing but the
 * JDK (16 or later). Microsoft's JDBC driver is told of it by two connection properties: {@code
 * socketFactoryClass=UnixSocketFactory} and {@code socketFactoryConstructorArg}, the socket's path.
 *
 * <p>The driver loads the class by the loader that loaded the driver, so the two belong on one class path.
 * It still looks the server's name up before it asks for a socket, so the name must be one that resolves:
 * {@code localhost} does. The name is also what the server's certificate is checked against.
 */
public final class UnixSocketFactory extends SocketFactory {
  private final UnixDomainSocketAddress path;

  /** For the driver, which hands over the value of {@code socketFactoryConstructorArg}. */
  public UnixSocketFactory(String path) {
    this.path = UnixDomainSocketAddress.of(path);
  }

  @Override
  public Socket createSocket() throws IOException {
    return new UnixSocket(path);
  }

  @Override
  public Socket createSocket(String host, int port) throws IOException {
    Socket socket = createSocket();
    socket.connect(new InetSocketAddress(host, port));
    return socket;
  }

  @Override
  public Socket createSocket(InetAddress host, int port) throws IOException {
    Socket socket = createSocket();
    socket.connect(new InetSocketAddress(host, port));
    return socket;
  }

  @Override
  public Socket createSocket(String host, int port, InetAddress from, int fromPort) throws IOException {
    return createSocket(host, port);
  }

  @Override
  public Socket createSocket(InetAddress host, int port, InetAddress from, int fromPort) throws IOException {
    return createSocket(host, port);
  }

  /**
   * A {@link Socket} over a channel, since a Unix-socket channel has no socket of its own to give: {@link
   * SocketChannel#socket()} throws for one. The channel never blocks, and each stream waits on a selector of
   * its own, which gives reads the time limit {@link #setSoTimeout} sets and lets one thread write, as the
   * driver does to cancel, while another waits to read.
   */
  private static final class UnixSocket extends Socket {
    private final UnixDomainSocketAddress path;
    private final SocketChannel channel;
    private final Waiter readable;
    private final Waiter writable;
    private volatile InetSocketAddress asked;
    private volatile int timeout;
    private volatile boolean closed;
    private boolean noDelay;
    private boolean keepAlive;

    UnixSocket(UnixDomainSocketAddress path) throws IOException {
      this.path = path;
      channel = SocketChannel.open(StandardProtocolFamily.UNIX);
      readable = new Waiter(SelectionKey.OP_READ);
      writable = new Waiter(SelectionKey.OP_WRITE);
    }

    @Override
    public void connect(SocketAddress endpoint) throws IOException {
      connect(endpoint, 0);
    }

    /** Connecting to a Unix socket on this machine succeeds or fails at once: there is nothing to time. */
    @Override
    public void connect(SocketAddress endpoint, int limit) throws IOException {
      try {
        channel.connect(path);
      } catch (IOException e) {
        close();
        throw new SocketException("The Unix socket " + path + " could not be connected to: " + e.getMessage(), e);
      }
      channel.configureBlocking(false);
      readable.register();
      writable.register();
      asked = (InetSocketAddress) endpoint;
    }

    @Override
    public InputStream getInputStream() {
      return new InputStream() {
        @Override
        public int read() throws IOException {
          byte[] one = new byte[1];
          return read(one, 0, 1) < 0 ? -1 : one[0] & 0xFF;
        }

        @Override
        public int read(byte[] into, int offset, int length) throws IOException {
          return length == 0 ? 0 : readable.move(ByteBuffer.wrap(into, offset, length), channel::read, timeout, false);
        }

        @Override
        public int available() {
          return 0;
        }

        @Override
        public void close() throws IOException {
          UnixSocket.this.close();
        }
      };
    }

    @Override
    public OutputStream getOutputStream() {
      return new OutputStream() {
        @Override
        public void write(int value) throws IOException {
          write(new byte[] {(byte) value}, 0, 1);
        }

        @Override
        public void write(byte[] from, int offset, int length) throws IOException {
          writable.move(ByteBuffer.wrap(from, offset, length), channel::write, 0, true);
        }

        @Override
        public void close() throws IOException {
          UnixSocket.this.close();
        }
      };
    }

    @Override
    public void close() throws IOException {
      closed = true;
      channel.close();
      readable.close();
      writable.close();
    }

    @Override
    public boolean isConnected() {
      return asked != null;
    }

    @Override
    public boolean isBound() {
      return asked != null;
    }

    @Override
    public boolean isClosed() {
      return closed;
    }

    @Override
    public int getSoTimeout() throws SocketException {
      open();
      return timeout;
    }

    @Override
    public void setSoTimeout(int limit) throws SocketException {
      open();
      timeout = limit;
    }

    /** The address that was asked for, which the driver names in its messages. */
    @Override
    public InetAddress getInetAddress() {
      return asked == null ? null : asked.getAddress();
    }

    @Override
    public int getPort() {
      return asked == null ? 0 : asked.getPort();
    }

    @Override
    public SocketAddress getRemoteSocketAddress() {
      return asked;
    }

    @Override
    public InetAddress getLocalAddress() {
      return InetAddress.getLoopbackAddress();
    }

    @Override
    public int getLocalPort() {
      return 0;
    }

    @Override
    public SocketAddress getLocalSocketAddress() {
      return new InetSocketAddress(getLocalAddress(), 0);
    }

    // What follows is TCP's, and means nothing here: kept, so that it reads back as it was set.

    @Override
    public void setTcpNoDelay(boolean on) {
      noDelay = on;
    }

    @Override
    public boolean getTcpNoDelay() {
      return noDelay;
    }

    @Override
    public void setKeepAlive(boolean on) {
      keepAlive = on;
    }

    @Override
    public boolean getKeepAlive() {
      return keepAlive;
    }

    @Override
    public String toString() {
      return "UnixSocket[" + path + "]";
    }

    private void open() throws SocketException {
      if (closed) {
        throw new SocketException("Socket is closed");
      }
    }

    private interface Move {
      int move(ByteBuffer bytes) throws IOException;
    }

    /** Moves bytes one way, waiting on a selector when the channel has none to give or no room to take them. */
    private final class Waiter {
      private final ReentrantLock turn = new ReentrantLock();
      private final Selector selector = Selector.open();
      private final int operation;

      Waiter(int operation) throws IOException {
        this.operation = operation;
      }

      void register() throws IOException {
        channel.register(selector, operation);
      }

      /** Moves some bytes, or {@code all} of them; -1 at the end of the stream; past the limit, throws. */
      int move(ByteBuffer bytes, Move move, int limit, boolean all) throws IOException {
        turn.lock();
        // A channel is closed by a thread that uses it while interrupted, which a TCP socket is not: the
        // interrupt is set aside for the while, and handed back.
        boolean interrupted = Thread.interrupted();
        try {
          long deadline = limit == 0 ? 0 : System.nanoTime() + limit * 1_000_000L;
          int moved = 0;
          while (true) {
            open();
            int now = move.move(bytes);
            if (now < 0) {
              return -1;
            }
            moved += now;
            if (all ? !bytes.hasRemaining() : moved > 0) {
              return moved;
            }
            if (now > 0) {
              continue;
            }
            long left = limit == 0 ? 0 : (deadline - System.nanoTime() + 999_999) / 1_000_000;
            if (limit != 0 && left <= 0) {
              throw new SocketTimeoutException("Read timed out");
            }
            selector.select(left);
            selector.selectedKeys().clear();
            interrupted |= Thread.interrupted();
          }
        } catch (java.nio.channels.ClosedChannelException | java.nio.channels.ClosedSelectorException e) {
          throw new SocketException("Socket closed", e);
        } finally {
          if (interrupted) {
            Thread.currentThread().interrupt();
          }
          turn.unlock();
        }
      }

      void close() throws IOException {
        selector.close();
      }
    }
  }
}
