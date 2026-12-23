# FRG-8800 CAT Controller

Compact Windows app for CAT control of the Yaesu FRG-8800 receiver over a USB/FTDI interface.

Freqs in the memory file are for Queensland Australia and Western Pacific Region. 
You can add/delete/edit/Import/Export them to suite your location
Either via this software or in Excel or other CSV software of your choice


## Build (once)
1. Extract the whole zip to a folder.
2. Double-click build.bat. It uses the C# compiler that comes with Windows
   and creates FRG8800CAT.exe. Nothing else is installed.

## Connect
SETUP > pick the COM port > Connect.  Port settings: 4800 baud, 8N2.

## Important: signal levels
The radio's CAT input is TTL with INVERTED polarity compared with a normal
TTL serial cable: 0 V = mark (idle), +5 V = space.
- A cable made for the FRG-8800 should already handle this.
- A plain FTDI TTL-232R-5V cable will not work as it comes. Invert TXD with
  FTDI's FT_PROG tool (Hardware Specific > Invert RS232 Signals > Invert TXD),
  or add an inverter stage.
- CAT jack: data = pin 3, ground = pin 1. Check against your manual.
- Never connect raw RS-232 (+/-12 V) straight to the radio.

## Good to know
- CAT on this radio is one way. The app cannot read the dial or meter back.
- While CAT is active the front panel tuning, mode and keypad are locked.
  Disconnect or close the app to release them; the radio then returns to the
  frequency it had before.
- FM needs the optional FM unit fitted.
- Range 150 kHz to 29999.975 kHz (VHF converter not covered).

## Using it
Keypad or keyboard digits, then ENT (kHz) or MHz (or the M key).
UP/DOWN (hold to repeat), arrow keys or mouse wheel tune. STEP cycles the size.
MEMORY opens the list; double-click a line to tune.  STORE saves what you see.
Popups stay open together and do not block the main window. Esc closes one.
MINI DISPLAY (or double-click the display) shows a small always-on-top
display. Drag it to move it, double-click it to go back, or right-click
for Full window, Minimise and Exit.

## Your data
%APPDATA%\FRG8800CAT\memories.csv  (previous version kept as .bak)
Close Excel before saving from the app.

## Troubleshooting
Nothing happens on the radio: check Setup shows bytes being sent, then check
polarity (above), the COM port number and the plug wiring. Try a byte delay of
20 ms. Some interfaces are powered from DTR or RTS: tick those boxes and reconnect.
