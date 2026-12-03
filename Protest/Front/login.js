const OTP_LENGTH = 6;

const CreateOtpDigits = (container, onChange, onEnter)=> {
	const inputs = [];
	const GetValue = ()=> inputs.map(o=> o.value).join("");
	const FirstEmpty = ()=> inputs.findIndex(o=> o.value === "");

	const Fill = (index, text)=> {
		const digits = text.replace(/\D/g, "");
		if (digits.length === 0) return;
		if (digits.length >= inputs.length) index = 0; //a whole code was pasted

		for (let i = 0; i < digits.length && index < inputs.length; i++) {
			inputs[index++].value = digits[i];
		}

		inputs[Math.min(index, inputs.length - 1)].focus();
		onChange(GetValue());
	};

	for (let i = 0; i < OTP_LENGTH; i++) {
		const input = document.createElement("input");
		input.type = "text";
		input.inputMode = "numeric";
		input.autocomplete = "off";
		input.spellcheck = false;
		input.setAttribute("aria-label", `Digit ${i + 1} of ${OTP_LENGTH}`);
		container.appendChild(input);
		inputs.push(input);

		input.onfocus = ()=> {
			const empty = FirstEmpty();
			if (empty > -1 && empty < i) { //don't leave gaps
				inputs[empty].focus();
				return;
			}
			input.setSelectionRange(input.value.length, input.value.length);
		};

		input.onkeydown = event=> {
			switch (event.key) {
			case "Backspace":
				event.preventDefault();
				if (input.value !== "") {
					input.value = "";
				}
				else if (i > 0) {
					inputs[i - 1].value = "";
					inputs[i - 1].focus();
				}
				onChange(GetValue());
				break;

			case "Delete":
				event.preventDefault();
				input.value = "";
				onChange(GetValue());
				break;

			case "ArrowLeft":
				event.preventDefault();
				if (i > 0) inputs[i - 1].focus();
				break;

			case "ArrowRight":
				event.preventDefault();
				if (i < inputs.length - 1) inputs[i + 1].focus();
				break;

			case "Enter":
				event.preventDefault();
				onEnter();
				break;
			}
		};

		//one character per box: replace the content instead of appending
		input.addEventListener("beforeinput", event=> {
			if (!event.inputType.startsWith("insert") || event.data === null) return;
			event.preventDefault();
			Fill(i, event.data);
		});

		input.onpaste = event=> {
			event.preventDefault();
			Fill(i, event.clipboardData.getData("text"));
		};

		input.oninput = ()=> { //fallback for input that can't be cancelled, like IME composition
			const text = input.value;
			input.value = "";
			if (/\d/.test(text)) {
				Fill(i, text);
			}
			else {
				onChange(GetValue());
			}
		};
	}

	return {
		get value() { return GetValue(); },
		clear: ()=> { for (const o of inputs) o.value = ""; },
		focus: ()=> (inputs[FirstEmpty()] ?? inputs[inputs.length - 1]).focus()
	};
};

let status = 1;
let token = null;
usernameInput.value = localStorage.getItem("last_username");
usernameInput.onkeyup = event=> {
	if (event.key==="Enter") passwordInput.focus();
};

passwordInput.onkeyup = event=> {
	if (event.key === "Enter") Login();
};

const otp = CreateOtpDigits(
	otpDigits,
	value=> { if (value.length === OTP_LENGTH) Login(); },
	()=> Login()
);

usernameInput.oninput = usernameInput.onchange = passwordInput.oninput = passwordInput.onchange = event=> {
	loginButton.style.opacity = usernameInput.value === "" || passwordInput.value === "" ? "0" : "1";
};

if (usernameInput.value.length === 0) {
	usernameInput.focus();
}
else {
	passwordInput.focus();
}

loginButton.onclick = ()=>Login();

let busy = false;
const Login = async ()=> {
	if (busy) return;

	switch (status) {
	//case -1: await TotpEnrollment(); break;
	case 1: await PrimaryLogin(); break;
	case 2: await SecondaryLogin(); break;
	}
};

const HandleResponse = json => {
	if (json.status === -1) { //enrollment required
		usernameInput.style.display = "none";
		passwordInput.style.display = "none";
		loginButton.style.display = "none";

		const enrollmentBox = document.createElement("div");
		enrollmentBox.style.backgroundColor = "rgb(224,224,224)";
		enrollmentBox.style.position = "absolute";
		enrollmentBox.style.width = "500px";
		enrollmentBox.style.height = "500px";
		enrollmentBox.style.left = "calc(50% - 250px)";
		enrollmentBox.style.top = "20px";
		enrollmentBox.style.border = "1px solid rgb(224,224,224)";
		enrollmentBox.style.borderRadius = "8px";
		enrollmentBox.style.animation = "enroll-in .8s 1 forwards";
		document.body.appendChild(enrollmentBox);

		const enrollTitle = document.createElement("div");
		enrollTitle.textContent = "Scan this QR code with your OTP app to enroll.";
		enrollTitle.style.color = "#202020";
		enrollTitle.style.fontWeight = "bold";
		enrollTitle.style.margin = "20px";
		enrollmentBox.appendChild(enrollTitle);

		const qrBox = document.createElement("div");
		qrBox.style.marginTop = "24px";
		enrollmentBox.appendChild(qrBox);

		const inputBox = document.createElement("div");
		inputBox.style.marginTop = "12px";
		inputBox.style.marginBottom = "12px";
		enrollmentBox.appendChild(inputBox);

		const optImage = document.createElement("img");
		optImage.src = "mono/mfa.svg";
		optImage.title = "OTP";
		optImage.width = 28;
		optImage.height = 28;
		inputBox.appendChild(optImage);

		const otpContainer = document.createElement("div");
		otpContainer.className = "otp-digits light";
		otpContainer.setAttribute("role", "group");
		otpContainer.setAttribute("aria-label", "One time password");
		inputBox.appendChild(otpContainer);

		const otpLabel = document.createElement("span");
		otpLabel.style.fontWeight = "bold";
		otpLabel.style.margin = "16px 0";
		enrollmentBox.appendChild(otpLabel);

		enrollmentBox.appendChild(document.createElement("br"));

		const enrollButton = document.createElement("input");
		enrollButton.type = "button";
		enrollButton.value = "Enroll";
		enrollmentBox.appendChild(enrollButton);

		const qrLib = document.createElement("script");
		qrLib.src = "qrcode/qrcode.js";
		document.body.appendChild(qrLib);

		qrLib.onload = ()=> {
			const label = `Pro-test:${usernameInput.value}`;
			new QRCode(qrBox, {
				text: `otpauth://totp/${label}?secret=${json.secret}&issuer=Pro-test`,
				width: 250,
				height: 250,
				colorDark: "#202020",
				colorLight: "transparent",
				correctLevel: QRCode.CorrectLevel.L
			});

			qrBox.childNodes[0].style.padding = "8px";
			qrBox.childNodes[0].style.border = "4px solid #202020";
			qrBox.childNodes[0].style.borderRadius = "8px";
		};

		const enrollOtp = CreateOtpDigits(
			otpContainer,
			value=> { enrollButton.style.opacity = value.length === OTP_LENGTH ? "1" : "0"; },
			()=> TotpEnrollment(usernameInput.value, json.token, enrollOtp, otpLabel)
		);

		enrollButton.onclick = ()=> {
			TotpEnrollment(usernameInput.value, json.token, enrollOtp, otpLabel);
		};

		enrollOtp.focus();
	}
	else if (json.status === 2) { //otp required
		usernameInput.setAttribute("readonly", true);
		passwordInput.setAttribute("readonly", true);
		otpBox.style.display = "block";
		messageLabel.style.visibility = "hidden";
		otp.focus();
	}
	else {
		location.replace("/");
	}

	status = json.status;
};

const PrimaryLogin = async ()=> {
	if (usernameInput.value === "" || passwordInput.value === "") return;

	loginButton.setAttribute("disabled", true);
	busy = true;

	try {
		const response = await fetch("auth", {
			method: "POST",
			credentials: "same-origin",
			body: `${status}${String.fromCharCode(127)}${usernameInput.value}${String.fromCharCode(127)}${passwordInput.value}`
		});

		if (response.status === 202) {
			localStorage.setItem("last_username", usernameInput.value);

			const json = await response.json();
			token = json.token;
			HandleResponse(json);
		}
		else {
			passwordInput.value="";
			messageLabel.style.visibility="visible";
			messageLabel.style.animation="shake 1s 1";
			locklatch.style.animation="fail .4s 1";
			setTimeout(()=> {
				messageLabel.style.animation="none";
				locklatch.style.animation="none";
			}, 1000);
		}
		loginButton.removeAttribute("disabled");
		busy = false;
	}
	catch (ex) {
		messageLabel.style.visibility="visible";
		messageLabel.style.color="red";
		messageLabel.textContent="Server is unreachable.";
		console.error(ex);
		loginButton.removeAttribute("disabled");
		busy = false;
	}
};

const SecondaryLogin = async ()=> {
	if (otp.value.length !== OTP_LENGTH) return;

	busy = true;

	try {
		const response = await fetch("auth", {
			method: "POST",
			credentials: "same-origin",
			body: `2${String.fromCharCode(127)}${usernameInput.value}${String.fromCharCode(127)}${token}${String.fromCharCode(127)}${otp.value}`
		});

		if (response.status === 202) {
			const json = await response.json();
			HandleResponse(json);
		}
		else {
			otp.clear();
			otp.focus();
			messageLabel.textContent = "OTP challenge failed.";
			messageLabel.style.visibility="visible";
			messageLabel.style.animation="shake 1s 1";
			locklatch.style.animation="fail .4s 1";
			setTimeout(()=> {
				messageLabel.style.animation="none";
				locklatch.style.animation="none";
			}, 1000);
		}

		loginButton.removeAttribute("disabled");
		busy = false;
	}
	catch (ex) {
		messageLabel.style.visibility = "visible";
		messageLabel.style.color = "red";
		messageLabel.textContent = "Server is unreachable.";
		console.error(ex);
		loginButton.removeAttribute("disabled");
		busy = false;
	}
};

const TotpEnrollment = async (username, token, digits, label)=> {
	if (digits.value.length !== OTP_LENGTH) return;

	busy = true;

	try {
		const response = await fetch("auth", {
			method: "POST",
			credentials: "same-origin",
			body: `-1${String.fromCharCode(127)}${username}${String.fromCharCode(127)}${token}${String.fromCharCode(127)}${digits.value}`
		});

		if (response.status === 202) {
			const json = await response.json();
			HandleResponse(json);
		}
		else {
			digits.clear();
			digits.focus();
			label.textContent = "Enrollment failed. Please try again.";
			label.style.color="red";
			setTimeout(()=> {
				label.style.animation="none";
			}, 1000);
		}

		loginButton.removeAttribute("disabled");
		busy = false;
	}
	catch (ex) {
		label.style.visibility = "visible";
		label.style.color = "red";
		label.textContent = "Server is unreachable.";
		console.error(ex);
		loginButton.removeAttribute("disabled");
		busy = false;
	}
};
