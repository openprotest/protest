"use strict";
class Terminal extends PtyHost {
	constructor(args) {
		super(args);

		this.SetTitle("Terminal");
		this.SetIcon("mono/terminal.svg");

		this.resizeAware = true;
		this.connectButton.disabled = true;

		this.Connect();
	}

	ConnectDialog() { //overrides
		this.Connect();
	}

	Connect() {
		this.statusBox.style.display = "initial";
		this.statusBox.style.backgroundImage = "url(mono/connect.svg)";
		this.statusBox.textContent = "Connecting...";
		this.content.appendChild(this.statusBox);

		if (this.ws != null) {
			try {
				this.ws.close();
			}
			catch {}
		}

		try {
			this.ws = new WebSocket(`${KEEP.isSecure ? "wss" : "ws"}://${window.location.host}/ws/terminal`);
		}
		catch {}

		//An A.R.E.S. session to take over, or a new shell. A take-over happens once, reconnecting opens a new shell.
		const attach = this.args.attach;
		delete this.args.attach;

		this.ws.onopen = ()=> {
			this.ws.send(attach ? JSON.stringify({attach}) : "");
		};

		this.ws.onclose = ()=> {
			this.statusBox.style.display = "initial";
			this.statusBox.style.backgroundImage = "url(mono/disconnect.svg)";
			this.statusBox.textContent = "Connection closed";
			this.content.appendChild(this.statusBox);
		};

		this.ws.onmessage = e=> {
			let json = JSON.parse(e.data);
			if (json.connected) {
				this.SetTitle("Terminal");
				this.statusBox.style.display = "none";
				this.AttachSession(this.ws, {tool:"terminal_session", target:null});

				this.content.focus();
				if (json.sessionRecording === true) this.ShowToast("This session is being recorded");
			}
			else if (json.error) {
				setTimeout(()=>{ this.ConfirmBox(json.error, true, "mono/error.svg"); }, 200);
			}
		};
	}
}
