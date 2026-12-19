# ONVIF schema files for metadata validation

`ver10/schema/metadatastream.xsd` and its ONVIF imports come from the official ONVIF specifications
repository, tag `26.06` (github.com/onvif/specs): `wsdl/ver10/schema/{metadatastream,common,onvif}.xsd`
and `wsdl/ver20/analytics/{humanface,humanbody}.xsd`.

`external/` holds the W3C/OASIS schemas those files import (wsn `b-2`, `bf-2`, `t-1`, WS-Addressing,
`xml`, `xmlmime`, SOAP envelope, XOP include).

Two test-only adjustments were made so the schemas compile offline with .NET's `XmlSchemaSet`:

- `schemaLocation` attributes point at the local files above instead of HTTP/W3C URLs.
- ONVIF's `xs:any namespace="##any"` extension wildcards after declared optional elements (and the two
  `##targetNamespace` ones that collide with same-namespace elements) are `namespace="##other"`, and
  the `EventStream` wildcard is dropped. .NET rejects the ONVIF content models as ambiguous (UPA);
  libxml2 only warns. The vendor extension used by the radar (`urn:onvifsim`) is another namespace, so
  it is still validated as an extension point.

Tests validate the radar's SampleFrame and live metadata documents against this set
(`RadarSessionTests`).
