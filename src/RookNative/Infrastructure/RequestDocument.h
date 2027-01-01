// RequestDocument.h
//
// Which document a request names: documentSerialNumber, in the address of a GET
// and in the JSON body of everything else. 0 means none, so the active document.
// No Rhino types, so that
// mcp_server/tests/test_closed_document_native_source.py can compile and run it.

#pragma once

#include <httplib/httplib.h>
#include <nlohmann/json.hpp>

#include <charconv>
#include <cstdint>
#include <limits>
#include <optional>
#include <stdexcept>
#include <string>

namespace Rook {

inline constexpr const char* kUnreadableAddressDocSn =
    "documentSerialNumber in the address must be given once, as a whole number from 0 to "
    "4294967295. Nothing was done.";

// The number in the address: 0 when there is none, empty when it cannot be read.
inline std::optional<unsigned int> ReadAddressDocSn(const httplib::Request& req)
{
    const size_t count = req.get_param_value_count("documentSerialNumber");
    if (count == 0)
        return 0u;

    const std::string text = req.get_param_value("documentSerialNumber");
    const char* end = text.data() + text.size();
    unsigned int docSn = 0;
    const auto read = std::from_chars(text.data(), end, docSn);
    if (count != 1 || read.ec != std::errc() || read.ptr != end)
        return std::nullopt;
    return docSn;
}

// What is wrong with the number in the address, or empty. Most handlers look
// only at the body, so the server asks this before any of them runs.
inline std::string AddressDocSnError(const httplib::Request& req)
{
    if (req.method != "GET")
    {
        return req.has_param("documentSerialNumber")
            ? "Send documentSerialNumber in the JSON body, not in the address. Nothing was done."
            : "";
    }
    return ReadAddressDocSn(req) ? "" : kUnreadableAddressDocSn;
}

// The document that the request names, 0 for none. Throws std::invalid_argument
// for a number that cannot be read, and for two different ones.
inline unsigned int RequestDocSn(const httplib::Request& req, const nlohmann::json& body)
{
    const std::optional<unsigned int> inAddress = ReadAddressDocSn(req);
    if (!inAddress)
        throw std::invalid_argument(kUnreadableAddressDocSn);

    unsigned int inBody = 0;
    if (const auto it = body.find("documentSerialNumber"); it != body.end())
    {
        // An unsigned value above the signed range turns negative here.
        const std::int64_t value = it->is_number_integer() ? it->get<std::int64_t>() : -1;
        if (value < 0 || value > (std::numeric_limits<unsigned int>::max)())
        {
            throw std::invalid_argument(
                "documentSerialNumber must be a whole number from 0 to 4294967295. Nothing was done.");
        }
        inBody = static_cast<unsigned int>(value);
    }

    if (*inAddress > 0 && inBody > 0 && *inAddress != inBody)
    {
        throw std::invalid_argument(
            "The address names documentSerialNumber " + std::to_string(*inAddress) +
            " and the body " + std::to_string(inBody) + ". Send one of them. Nothing was done.");
    }
    return *inAddress > 0 ? *inAddress : inBody;
}

// The document for a commit whose analysis remembers the one it was made in.
// Throws std::invalid_argument if the caller names another.
inline unsigned int CommitDocSn(unsigned int requested, unsigned int remembered)
{
    if (requested > 0 && remembered > 0 && requested != remembered)
    {
        throw std::invalid_argument(
            "This analysisToken belongs to another document (documentSerialNumber " +
            std::to_string(remembered) + ") than the one this call names (documentSerialNumber " +
            std::to_string(requested) + "). Nothing was written. "
            "Run /road/intersection/analyze again in that document.");
    }
    return requested > 0 ? requested : remembered;
}

} // namespace Rook
