namespace HPD.Agent.ToolHarness.Coding.Debugging.Adapters;

/// <summary>
/// Some debuggers listen on a port instead of using their standard streams, and a port in a sandbox or container cannot be reached from outside.
/// A relay starts the debugger there, connects to its port, and speaks for it over the standard streams. Each is written in what its debugger
/// needs anyway, so that nothing has to be installed. None of them asks who connects, so they are only used where nobody else can: in a container,
/// and in a sandbox on Linux without all of the internet (see <see cref="BuiltInBehavioralDebugAdapterFactory.OpenToOthers"/>).
/// </summary>
internal static class DebugPortRelay
{
    /// <summary>For a debugger that has the program's output in its own protocol. Its arguments are the debugger's command.</summary>
    internal static DebugAdapterTransportPlan Shell(DebugAdapterTransportPlan debugger) => Through(debugger, "sh", "-c", ShellScript, "hpd-relay");

    /// <summary>For Ruby's debugger, whose program writes to the debugger's own streams: the relay tells the client what it writes.</summary>
    internal static DebugAdapterTransportPlan Ruby(DebugAdapterTransportPlan debugger) => Through(debugger, "ruby", "-e", RubyScript, "--");

    /// <summary>
    /// For the JavaScript debugger, which debugs the program in a second session on a second connection. The relay opens it, repeats what the first
    /// was told, and shows the client one session.
    /// </summary>
    internal static DebugAdapterTransportPlan JavaScript(DebugAdapterTransportPlan debugger) => Through(debugger, "node", "-e", JavaScriptScript, "--");

    private static DebugAdapterTransportPlan Through(DebugAdapterTransportPlan debugger, string program, params string[] arguments) =>
        debugger with { Command = program, Arguments = [.. arguments, debugger.Command, .. debugger.Arguments] };

    private const string ShellScript = """
        said=$(mktemp) || exit 1
        "$@" >"$said" 2>&1 </dev/null &
        debugger=$!
        while :; do
          port=$(sed -n 's/.*127\.0\.0\.1:\([0-9][0-9]*\).*/\1/p' "$said" | head -n 1)
          [ -n "$port" ] && break
          kill -0 "$debugger" 2>/dev/null || { cat "$said" >&2; rm -f "$said"; exit 1; }
          sleep 0.05
        done
        rm -f "$said"
        if command -v bash >/dev/null 2>&1; then
          exec bash -c 'exec 3<>"/dev/tcp/127.0.0.1/$0" || exit 1; cat <&0 >&3 & exec cat <&3' "$port"
        elif command -v nc >/dev/null 2>&1; then
          exec nc 127.0.0.1 "$port"
        fi
        echo "It listens on a port, and neither bash nor nc is here to connect to it." >&2
        exit 1
        """;

    private const string RubyScript = """
        require "json"
        require "open3"
        require "socket"
        $stdout.binmode
        lock = Mutex.new
        say = ->(bytes) { lock.synchronize { $stdout.write(bytes); $stdout.flush } }
        frame = ->(body) { "Content-Length: #{body.bytesize}\r\n\r\n#{body}" }
        show = lambda do |category, text|
          say.(frame.(JSON.generate({ seq: 0, type: "event", event: "output", body: { category: category, output: text.dup.force_encoding("UTF-8").scrub } })))
        end
        _, output, errors, debugger = Open3.popen3(*ARGV)
        said = +""
        port = nil
        while port.nil? && (line = errors.gets)
          said << line
          port = line[/TCP\/IP \([^)]*:(\d+)\)/, 1]
        end
        abort(said) unless port
        connection = TCPSocket.new("127.0.0.1", port.to_i)
        shown = [[output, "stdout"], [errors, "stderr"]].map do |stream, category|
          Thread.new { while (line = stream.gets); show.(category, line) unless line.start_with?("DEBUGGER"); end }
        end
        Thread.new { IO.copy_stream($stdin, connection); Process.kill("KILL", debugger.pid) rescue nil }
        last = nil
        while (header = connection.gets("\r\n\r\n"))
          # Before it knows its client it also says what it says to a person, which is not for this one.
          message = connection.read(header[/Content-Length: *(\d+)/i, 1].to_i)
          # The program may still be writing when its debugger says that it ended.
          JSON.parse(message)["event"] == "terminated" ? last = message : say.(frame.(message))
        end
        shown.each { |thread| thread.join(5) }
        say.(frame.(last || JSON.generate({ seq: 0, type: "event", event: "terminated" })))
        """;

    private const string JavaScriptScript = """
        const { spawn } = require("child_process"), net = require("net");
        const [command, ...args] = process.argv.slice(1);
        const OWN = 1000000000;                       // the relay's own requests, which the client did not make
        let first, second, toSecond = false, own = OWN;
        const early = [], told = new Map(), ids = new Map(), answers = new Map();

        function read(stream, each) {
          let rest = Buffer.alloc(0);
          stream.on("data", (data) => {
            rest = Buffer.concat([rest, data]);
            for (;;) {
              const header = rest.indexOf("\r\n\r\n");
              if (header < 0) return;
              const end = header + 4 + Number(/Content-Length: *(\d+)/i.exec(rest.toString("latin1", 0, header))[1]);
              if (rest.length < end) return;
              const message = JSON.parse(rest.toString("utf8", header + 4, end));
              rest = rest.subarray(end);
              each(message);
            }
          });
        }
        function write(stream, message) {
          if (message.event === "output" && message.body.category === "telemetry") return;
          const text = JSON.stringify(message);
          stream.write(`Content-Length: ${Buffer.byteLength(text)}\r\n\r\n${text}`);
        }
        const connect = (port, each) => {
          const socket = net.connect(port, "127.0.0.1");
          socket.on("error", (error) => { console.error(error.message); process.exit(1); });
          read(socket, each);
          return socket;
        };
        const ask = (command, args, answered) => { own++; answers.set(own, answered); write(second, { seq: own, type: "request", command, arguments: args }); };

        function fromClient(message) {
          if (!first) return early.push(message);
          // Without this it does not start the program's session.
          if (message.command === "initialize") message.arguments.supportsStartDebuggingRequest = true;
          if (message.type === "request" && (message.command === "initialize" || message.command.startsWith("set")))
            told.set(message.command + (message.arguments?.source?.path ?? ""), { ...message });
          if (toSecond && message.command === "disconnect") write(first, { ...message, seq: ++own });
          write(toSecond ? second : first, message);
        }

        function fromFirst(port, message) {
          if (message.type === "request" && message.command === "startDebugging") {
            write(first, { seq: ++own, type: "response", request_seq: message.seq, command: message.command, success: !second });
            if (!second) start(port, message.arguments);
          } else if (message.type === "response" && message.request_seq >= OWN) {
          } else if (message.type === "event" && second && message.event !== "output") {
          } else {
            const request = message.type === "response" && [...told.values()].find((one) => one.seq === message.request_seq);
            if (request) request.breakpoints = message.body?.breakpoints;
            write(process.stdout, message);
          }
        }

        function start(port, { request, configuration }) {
          second = connect(port, (message) => {
            if (message.type === "response" && answers.has(message.request_seq)) {
              if (!message.success) console.error(message.message);
              return answers.get(message.request_seq)?.(message);
            }
            if (message.type === "request" && message.command === "startDebugging")
              return write(second, { seq: ++own, type: "response", request_seq: message.seq, command: message.command, success: false });
            if (message.type === "event" && message.event === "initialized") return tell();
            // The client knows the breakpoints by the numbers of the first session.
            if (message.event === "breakpoint" && ids.has(message.body.breakpoint.id)) message.body.breakpoint.id = ids.get(message.body.breakpoint.id);
            if (message.event === "stopped") message.body.hitBreakpointIds = message.body.hitBreakpointIds?.map((id) => ids.get(id) ?? id);
            for (const breakpoint of (message.type === "response" && message.body?.breakpoints) || []) ids.delete(breakpoint.id);
            write(process.stdout, message);
          });
          ask("initialize", told.get("initialize").arguments, () => ask(request, configuration));
        }
        function tell() {
          for (const { command, arguments: args, breakpoints } of told.values())
            if (command !== "initialize")
              ask(command, args, (message) => (message.body?.breakpoints ?? []).forEach((breakpoint, index) => {
                const id = breakpoints?.[index]?.id;
                if (id === undefined) return;
                ids.set(breakpoint.id, id);
                write(process.stdout, { seq: ++own, type: "event", event: "breakpoint", body: { reason: "changed", breakpoint: { ...breakpoint, id } } });
              }));
          ask("configurationDone", {}, () => { toSecond = true; });
        }

        const debuggerProcess = spawn(command, args, { stdio: ["ignore", "pipe", "inherit"] });
        debuggerProcess.on("error", (error) => { console.error(error.message); process.exit(1); });
        debuggerProcess.on("exit", (code) => process.exit(code ?? 1));
        let said = "";
        debuggerProcess.stdout.on("data", (data) => {
          const port = !first && /listening at .*:(\d+)/.exec(said += data)?.[1];
          if (!port) return;
          first = connect(Number(port), (message) => fromFirst(Number(port), message));
          early.splice(0).forEach(fromClient);
        });
        read(process.stdin, fromClient);
        process.stdin.on("end", () => { debuggerProcess.kill(); process.exit(0); });
        """;
}
