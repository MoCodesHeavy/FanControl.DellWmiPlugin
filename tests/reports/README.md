# Reports from real laptops

Save the text of a report from an issue here as `<model>-<bios>.txt`, exactly as posted. The tests read every
file in this folder and fail if a change to the rules would judge a stage differently than the report says.

If the plugin got a laptop wrong, correct the verdict after `->` in the file first, then change the rules until
the tests pass. That way the laptop stays fixed.

Files starting with `simulated-` come from the simulated laptop in the tests, not from real hardware.
