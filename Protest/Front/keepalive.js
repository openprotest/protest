"use strict";

const KEEP = {
	isSecure: window.location.href.toLowerCase().startsWith("https://"),
	socket: null,
	version: "0",
	username: "",
	color: "var(--clr-accent)",
	authorization: [],
	zones: [],
	reconnectCount: 0,
	redDot: document.createElement("div"),
	sessionTtlMapping: { 1:1, 2:2, 3:3, 4:4, 5:5, 6:6, 7:7, 8:14, 9:21, 10:28 },
	ipv4Regex: /^(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]\d|\d)(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]\d|\d)){3}$/,

	Initialize: ()=> {
		KEEP.socket = new WebSocket(`${KEEP.isSecure ? "wss" : "ws"}://${window.location.host}/ws/keepalive`);

		KEEP.socket.onopen = ()=> {
			KEEP.reconnectCount = 0;

			if (KEEP.redDot.parentElement) {
				container.removeChild(KEEP.redDot);
			}

			setTimeout(() => {
				if (localStorage.getItem("cookie_lifetime") && parseInt(localStorage.getItem("cookie_lifetime")) != 5) {
					KEEP.socket.send(JSON.stringify({
						type: "update-session-ttl",
						ttl: KEEP.sessionTtlMapping[localStorage.getItem("cookie_lifetime")]
					}));
				}
			}, 100);
		};

		KEEP.socket.onclose = ()=> {
			KEEP.redDot.className = "red-dot";
			container.appendChild(KEEP.redDot);

			setTimeout(()=> {
				if (KEEP.reconnectCount >= 3) {
					KEEP.DisconnectNotification();
				}
				else {
					KEEP.reconnectCount++;
					KEEP.Initialize();
				}
			}, 1000);
		};

		KEEP.socket.onmessage = event=> {
			try {
				const message = JSON.parse(event.data);
				KEEP.MessageHandler(message);
			} catch (e) {
				console.error("Invalid message", e);
			}
		};
	},

	ParseRange: string=> {
		const dashSplit = string.split("-").map(o=>o.trim());
		const slashSplit = string.split("/").map(o=>o.trim());

		if (dashSplit.length === 2) {
			let ipA = dashSplit[0].split(".").map(o=>parseInt(o));
			let ipB = dashSplit[1].split(".").map(o=>parseInt(o));

			const first = ipA[0] * 256*256*256 + ipA[1] * 256*256 + ipA[2] * 256 + ipA[3];
			const last = ipB[0] * 256*256*256 + ipB[1] * 256*256 + ipB[2] * 256 + ipB[3];

			return {
				first: first,
				last: last
			};
		}
		else if (slashSplit.length === 2) {
			let gw = slashSplit[0].split(".").map(o=>parseInt(o));

			if (gw.length != 4 || gw.find(o=> o<0 || o>255)) {
				return {};
			}

			let cidr = parseInt(slashSplit[1]);
			let octet = Math.floor(cidr / 8);
			let target = cidr % 8;

			let mask = [0,0,0,0];
			for (let i=0; i<octet; i++) { mask[i] = 255; }
			for (let i=octet+1; i<4; i++) { mask[i] = 0; }
			let v = 0;
			for (let i=0; i<target; i++) { v += 2 ** (7-i); }
			mask[octet] = v;

			const first =
				(gw[0] & mask[0]) * 256*256*256 +
				(gw[1] & mask[1]) * 256*256 +
				(gw[2] & mask[2]) * 256 +
				(gw[3] & mask[3]);

			const last =
				(gw[0] | (255 - mask[0])) * 256*256*256 +
				(gw[1] | (255 - mask[1])) * 256*256 +
				(gw[2] | (255 - mask[2])) * 256 +
				(gw[3] | (255 - mask[3]));

			return {
				first: first,
				last: last,
				cidr: cidr
			};
		}
		else {
			return {};
		}
	},

	MatchZone: ip=>{
		if (!ip.match(KEEP.ipv4Regex)) return null;
		const split = ip.split(".").map(o=>parseInt(o));
		const n = split[0]*256*256*256 + split[1]*256*256 + split[2]*256 + split[3];
		return KEEP.zones.find(o => n >= o.first && n <= o.last)?.color;
	},

	UpdateAuthorization: authorization=> {
		KEEP.authorization = authorization;
		for (let i=0; i<WIN.array.length; i++) {
			WIN.array[i].UpdateAuthorization();
		}
	},

	MessageHandler: message=> {
		switch (message.action) {
		case "init": {
			KEEP.version = message.version;
			KEEP.username = message.username;
			KEEP.color = message.color;
			const authorizationChanged = KEEP.authorization.length !== message.authorization.length
				|| KEEP.authorization.some((permission, index)=> permission !== message.authorization[index]);
			usernameLabel.textContent = KEEP.username;
			if (authorizationChanged) KEEP.UpdateAuthorization(message.authorization);
			break;
		}

		case "log":
			WIN.array.filter(win=> win instanceof Log).forEach(log=> log.Add(message.msg));
			break;

		case "syslog":
			if (typeof Syslog === "undefined") break;
			WIN.array.filter(win=> win instanceof Syslog).forEach(syslog=> syslog.AddLive(message.lines));
			break;

		case "syslog-listeners":
			if (typeof Syslog === "undefined") break;
			WIN.array.filter(win=> win instanceof Syslog).forEach(syslog=> syslog.ListenersChanged());
			break;

		case "snmptraps":
			if (typeof SnmpTraps === "undefined") break;
			WIN.array.filter(win=> win instanceof SnmpTraps).forEach(traps=> traps.AddLive(message.lines));
			break;

		case "snmptraps-listeners":
			if (typeof SnmpTraps === "undefined") break;
			WIN.array.filter(win=> win instanceof SnmpTraps).forEach(traps=> traps.ListenersChanged());
			break;

		case "force-reload":
			location.reload();
			break;

		case "update-rbac":
			KEEP.UpdateAuthorization(message.authorization);
			break;

		case "zones":
			KEEP.zones = message.list;

			for (let i=0; i<KEEP.zones.length; i++) {
				const range = KEEP.ParseRange(KEEP.zones[i].network);
				if (range.first == null || range.last == null) continue;

				KEEP.zones[i].first = range.first;
				KEEP.zones[i].last = range.last;
				KEEP.zones[i].priority = range.cidr ? range.cidr : 0;
			}

			KEEP.zones = KEEP.zones.filter(o=>o.first && o.last);

			break;

		case "dhcp-range":
			KEEP.dhcpRange = message.list;
			for (let i=0; i<KEEP.dhcpRange.length; i++) {
				const range = KEEP.ParseRange(KEEP.dhcpRange[i].network);
				if (range.first == null || range.last == null) continue;

				KEEP.dhcpRange[i].first = range.first;
				KEEP.dhcpRange[i].last = range.last;
			}

			KEEP.dhcpRange = KEEP.dhcpRange.filter(o=>o.first && o.last);

			break;

		case "update":
			if (message.type === "device") {
				if (LOADER.devices.version === message.version) break;

				LOADER.devices.data[message.target] = message.obj;

				const view = WIN.array.find(o=> o instanceof DeviceView && o.args.file === message.target);
				if (view) {
					view.link = LOADER.devices.data[message.target];
					view.InitializePreview();
				}

				for (let i=0; i<WIN.array.length; i++) { //each devices list
					if (!(WIN.array[i] instanceof DevicesList)) continue;
					WIN.array[i].RefreshList();
				}

				LOADER.devices.version = message.version;
			}
			else if (message.type === "user") {
				if (LOADER.users.version === message.version) break;

				LOADER.users.data[message.target] = message.obj;

				const view = WIN.array.find(o=> o instanceof UserView && o.args.file === message.target);
				if (view) {
					view.link = LOADER.users.data[message.target];
					view.InitializePreview();
				}

				for (let i=0; i<WIN.array.length; i++) { //each users list
					if (!(WIN.array[i] instanceof UsersList)) continue;
					WIN.array[i].RefreshList();
				}

				LOADER.users.version = message.version;
			}
			break;

		case "delete":
			if (message.type === "device") {
				if (LOADER.devices.version === message.version) break;

				const view = WIN.array.find(o=> o instanceof DeviceView && o.args.file === message.target);
				if (view) view.Close();

				delete LOADER.devices.data[message.target];
				LOADER.devices.version = message.version;

				for (let i=0; i<WIN.array.length; i++) { //each devices list
					if (!(WIN.array[i] instanceof DevicesList)) continue;
					WIN.array[i].RefreshList();
				}
			}
			else if (message.type === "user") {
				if (LOADER.users.version === message.version) break;

				const view = WIN.array.find(o=> o instanceof UserView && o.args.file === message.target);
				if (view) view.Close();

				delete LOADER.users.data[message.target];
				LOADER.users.version = message.version;

				for (let i=0; i<WIN.array.length; i++) { //each users list
					if (!(WIN.array[i] instanceof UsersList)) continue;
					WIN.array[i].RefreshList();
				}
			}
			break;

		case "start-fetch":
			for (let i=0; i<WIN.array.length; i++) {
				if (!(WIN.array[i] instanceof Fetch)) continue;
				WIN.array[i].taskTab.style.visibility = "visible";
				WIN.array[i].taskTab.style.animation = "slide-in .4s 1";
			}
			break;

		case "cancel-fetch":
			for (let i=0; i<WIN.array.length; i++) {
				if (!(WIN.array[i] instanceof Fetch)) continue;
				WIN.array[i].statusValueLabel.textContent = "Canceling";
			}
			break;

		case "update-fetch":
			for (let i=0; i<WIN.array.length; i++) {
				if (!(WIN.array[i] instanceof Fetch)) continue;
				WIN.array[i].statusValueLabel.textContent = message.task.status;
				WIN.array[i].progressValueLabel.textContent = `${message.task.completed}/${message.task.total}`;
				WIN.array[i].etcValueLabel.textContent = message.task.etc;
				WIN.array[i].progressBarInner.style.width = `${100 * message.task.completed / message.task.total}%`;
				WIN.array[i].taskTab.style.visibility = "visible";
				WIN.array[i].taskTab.style.animation = "slide-in .4s 1";
			}
			break;

		case "finish-fetch":
			for (let i=0; i<WIN.array.length; i++) {
				if (!(WIN.array[i] instanceof Fetch)) continue;
				WIN.array[i].ShowPending(message.task);
			}
			break;

		case "abort-fetch":
		case "discard-fetch":
		case "approve-fetch":
			for (let i=0; i<WIN.array.length; i++) {
				if (!(WIN.array[i] instanceof Fetch)) continue;
				WIN.array[i].ShowDevices();
				WIN.array[i].tabsList[0].className = "v-tab-selected";
				WIN.array[i].taskTab.style.visibility = "hidden";
			}
			break;

		case "issues":
			for (let i=0; i<WIN.array.length; i++) {
				if (!(WIN.array[i] instanceof Issues)) continue;
				if (WIN.array[i].ws === null) {
					WIN.array[i].Connect();
				}
			}
			break;

		case "ares-shared":
			for (let i=0; i<WIN.array.length; i++) {
				if (!(WIN.array[i] instanceof Ares)) continue;
				WIN.array[i].SharedConversationChanged(message.id);
			}
			break;

		case "chat-text":
		case "chat-image":
		case "chat-emoji":
		case "chat-command": {
			let chatCount = 0;
			let isChatFocused = false;
			for (let i=0; i<WIN.array.length; i++) {
				if (!(WIN.array[i] instanceof Chat)) continue;

				if (localStorage.getItem("focus_chat_window") === "true") {
					if (WIN.array[i].isMinimized) {
						WIN.array[i].Minimize(false); //restore
					}
					WIN.array[i].BringToFront();
				}

				WIN.array[i].HandleMessage(message);
				if (WIN.focused === WIN.array[i]) isChatFocused = true;
				chatCount++;
			}

			if (chatCount === 0) {
				const newChat = new Chat();
				if (localStorage.getItem("focus_chat_window") !== "true") {
					newChat.win.style.display = "none";
					newChat.Minimize();
				}

				setTimeout(()=>{newChat.win.style.display = "initial";}, WIN.ANIME_DURATION);
			}

			if (message.sender !== KEEP.username
				&& (document.hidden || !isChatFocused)
				&& localStorage.getItem("enable_notification_sound") !== "false") {
				UI.PlayNotificationSound();
			}

			break;
		}

		case "chat-join":
		case "chat-join-refused":
		case "chat-presence":
		case "chat-leave":
		case "chat-offer":
		case "chat-answer":
		case "chat-ice":
			for (let i=0; i<WIN.array.length; i++) {
				if (!(WIN.array[i] instanceof Chat)) continue;
				WIN.array[i].HandleMessage(message, true);
			}
			break;

		case "view-device-open":
			for (let i=0; i<WIN.array.length; i++) {
				if (!(WIN.array[i] instanceof DeviceView)) continue;
				if (WIN.array[i].args.file !== message.file) continue;

				const current = WIN.array[i].team.querySelector(`#user-${CSS.escape(message.username)}`);
				if (current) continue;

				const userIcon = document.createElement("div");
				userIcon.id = `user-${message.username}`;
				userIcon.setAttribute("tip-below", message.alias);
				WIN.array[i].team.appendChild(userIcon);

				const innerIcon = document.createElement("div");
				innerIcon.style.backgroundColor = message.color;
				userIcon.appendChild(innerIcon);
			}
			break;

		case "view-device-close":
			for (let i=0; i<WIN.array.length; i++) {
				if (!(WIN.array[i] instanceof DeviceView)) continue;
				if (WIN.array[i].args.file !== message.file) continue;

				const current = WIN.array[i].team.querySelector(`#user-${CSS.escape(message.username)}`);
				if (current) {
					WIN.array[i].team.removeChild(current);
					break;
				}
			}
			break;

		case "view-user-open":
			for (let i=0; i<WIN.array.length; i++) {
				if (!(WIN.array[i] instanceof UserView)) continue;
				if (WIN.array[i].args.file !== message.file) continue;

				const current = WIN.array[i].team.querySelector(`#user-${CSS.escape(message.username)}`);
				if (current) continue;

				const userIcon = document.createElement("div");
				userIcon.id = `user-${message.username}`;
				userIcon.setAttribute("tip-below", message.alias);
				WIN.array[i].team.appendChild(userIcon);

				const innerIcon = document.createElement("div");
				innerIcon.style.backgroundColor = message.color;
				userIcon.appendChild(innerIcon);
			}
			break;

		case "view-user-close":
			for (let i=0; i<WIN.array.length; i++) {
				if (!(WIN.array[i] instanceof UserView)) continue;
				if (WIN.array[i].args.file !== message.file) continue;

				const current = WIN.array[i].team.querySelector(`#user-${CSS.escape(message.username)}`);
				if (current) {
					WIN.array[i].team.removeChild(current);
					break;
				}
			}
			break;

		default:
			console.warn("unrecognized action: " + message.action);
			break;
		}
	},

	PushNotification: msg=> {
		const notificationBox = document.createElement("div");
		notificationBox.className = "notification-box";
		container.appendChild(notificationBox);

		const message = document.createElement("div");
		message.textContent = msg;
		message.style.height = "64px";
		message.style.fontSize = "16px";
		message.style.fontWeight = "600";
		notificationBox.appendChild(message);

		const buttonsBox = document.createElement("div");
		buttonsBox.style.paddingTop = "16px";
		notificationBox.appendChild(buttonsBox);

		return {
			notificationBox: notificationBox,
			message: message,
			buttonsBox: buttonsBox
		};
	},

	DisconnectNotification: ()=> {
		const notification = KEEP.PushNotification("The connection to the server has been lost.");

		const reconnectButton = document.createElement("input");
		reconnectButton.type = "button";
		reconnectButton.value = "Connect";
		reconnectButton.style.height = "30px";

		const reloadButton = document.createElement("input");
		reloadButton.type = "button";
		reloadButton.value = "Reload";
		reloadButton.style.height = "30px";

		const ignoreButton = document.createElement("input");
		ignoreButton.type = "button";
		ignoreButton.value = "Ignore";
		ignoreButton.style.height = "30px";

		notification.buttonsBox.append(reconnectButton, reloadButton, ignoreButton);

		reconnectButton.onclick = ()=> {
			KEEP.Initialize();

			notification.notificationBox.style.opacity = "0";
			setTimeout(()=> {
				if (notification.notificationBox.parentElement) {
					container.removeChild(notification.notificationBox);
				}
			}, 400);
		};

		reloadButton.onclick = ()=> location.reload();

		ignoreButton.onclick = ()=> {
			notification.notificationBox.style.opacity = "0";
			setTimeout(()=> {
				if (notification.notificationBox.parentElement) {
					container.removeChild(notification.notificationBox);
				}
			}, 400);
		};
	}
};
