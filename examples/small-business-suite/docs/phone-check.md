# Phone check, ten minutes

**Not done yet.** So far the suite has been tried only in a desktop browser set to the size of a phone, never on a real one. Do this once on
one Android phone and once on one iPhone before the hotel depends on them, and then briefly on every other phone. If a step goes
differently, stop and write down what the screen said.

Before you start: the suite runs on its computer, the phone is on the hotel's Wi-Fi, you have a front desk sign-in, and one room is free
next week. The address is the one in `settings.txt`, here `192.168.1.10`.

| | Do this | It is right when | Android | iPhone |
| ---: | :--- | :--- | :---: | :---: |
| 1 | Only if the suite makes its own certificate: open `http://192.168.1.10/suite-certificate.crt` and accept it as the README says under HTTPS | The phone lists it as trusted. On an iPhone there are two places: the profile, and **Certificate Trust Settings** | | |
| 2 | Open `https://192.168.1.10`. Use Chrome on Android and Safari on an iPhone | No warning, and the sign-in page opens | | |
| 3 | Put it on the home screen. Chrome: menu, Add to Home screen or Install app. Safari: Share, Add to Home Screen. Close the browser and open it **from the new icon** | It opens without the browser's address line | | |
| 4 | Sign in, then **Setup, This device**. Wait up to two minutes | Every line under **Working here** says **Yes** | | |
| 5 | Turn on flight mode. If Wi-Fi stays on, turn it off too. Close the suite completely and open it from the icon | It opens, and shows **No internet** or a cloud with a line through it | | |
| 6 | **New booking**, **Coming later**, next week, guest "Test Phone", **Save booking** | It says it is kept on this device and sent later. A **1** stands beside the cloud | | |
| 7 | Close the suite completely again, wait a minute, open it from the icon | The **1** is still there, and "Test Phone" is in the **Room calendar** | | |
| 8 | Turn flight mode off and Wi-Fi on. Keep the suite open and wait a minute | The **1** goes away. On another device, "Test Phone" is there **once**, with a number | | |
| 9 | Open the booking, **Print bill**, **Bill, full page**, **Print**. Without a printer, look at the preview | The whole page fits, nothing is cut off, and its foot says **Not an official receipt** | | |
| 10 | **Cancel booking** with the reason "phone check". Lock the phone and unlock it | The room is free again. The phone asks for its code or finger | | |

Phone and version: ____________________ and ____________________ Date: ____________ Done by: ____________________

**If step 4 or 5 fails**, the phone does not trust the certificate yet: do step 1 again. **If step 7 fails**, use that phone only with
a connection. **An iPhone may clear what a page keeps when the page is not used for some time**, above all when it is not on the home screen. So
always open the suite from its icon, and send what waits before a phone is put away for days.
