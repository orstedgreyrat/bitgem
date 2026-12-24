// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#include <bitgem/consensus/balances.h>

#include <coins.h>
#include <consensus/params.h>
#include <hash.h>
#include <logging.h>
#include <streams.h>
#include <util/fs_helpers.h>

#include <algorithm>
#include <cstring>

namespace gembal {
namespace {
constexpr unsigned char FILE_MAGIC[6]{'G', 'E', 'M', 'B', 'A', 'L'};
constexpr uint8_t FILE_VERSION{2}; // 2: with the account state
} // namespace

bool HasCommitment(int height, const Consensus::Params& params)
{
    return params.nBalanceListInterval > 0 && height > 0 && height % params.nBalanceListInterval == 0;
}

bool IsBase(int height, const Consensus::Params& params)
{
    return HasCommitment(height + 1, params);
}

int KeepFrom(int tip_height, const Consensus::Params& params)
{
    const int n = params.nBalanceListInterval;
    if (n <= 0) return -1;
    const int deep = tip_height - params.nKeepBlocks; // a list must be at least this deep
    if (deep < n - 1) return -1;
    return (deep + 1) / n * n - 1;
}

uint256 Commitment(const uint256& coins_hash, const gemfinal::Ledger& ledger)
{
    HashWriter l;
    l << ledger;
    HashWriter h;
    h << std::span<const unsigned char>{TAG} << coins_hash << l.GetHash();
    return h.GetHash();
}

CScript CommitmentScript(const uint256& commitment)
{
    std::vector<unsigned char> data(std::begin(TAG), std::end(TAG));
    data.insert(data.end(), commitment.begin(), commitment.end());
    return CScript() << OP_RETURN << data;
}

std::optional<uint256> FindCommitment(const CTransaction& coinbase)
{
    std::optional<uint256> found;
    for (const CTxOut& out : coinbase.vout) {
        const CScript& s = out.scriptPubKey;
        // OP_RETURN, push of 36 bytes, "GEMB", 32 bytes
        if (s.size() == 38 && s[0] == OP_RETURN && s[1] == 36 && std::equal(std::begin(TAG), std::end(TAG), s.begin() + 2)) {
            uint256 c;
            std::copy(s.begin() + 6, s.end(), c.begin());
            found = c;
        }
    }
    return found;
}

fs::path ListPath(const fs::path& dir, int base_height, const uint256& base_hash)
{
    return dir / fs::u8path(strprintf("balances-%07d-%s.dat", base_height, base_hash.ToString()));
}

std::optional<ListInfo> HashAndWrite(CCoinsViewCursor& cursor, const uint256& base_hash, int base_height, const gemfinal::Ledger& ledger, std::span<const unsigned char> accounts, const fs::path* path)
{
    ListInfo info;
    info.accounts.assign(accounts.begin(), accounts.end());
    info.base_hash = base_hash;
    info.base_height = base_height;
    info.ledger = ledger;
    std::optional<AutoFile> file;
    fs::path temp;
    if (path) {
        temp = *path + ".tmp";
        file.emplace(fsbridge::fopen(temp, "wb"));
        if (file->IsNull()) {
            LogError("Balance list: cannot write %s", fs::PathToString(temp));
            return std::nullopt;
        }
        *file << std::span<const unsigned char>{FILE_MAGIC} << FILE_VERSION << base_hash << base_height;
    }
    HashWriter coins;
    COutPoint key;
    Coin coin;
    try {
        for (; cursor.Valid(); cursor.Next()) {
            if (!cursor.GetKey(key) || !cursor.GetValue(coin)) continue;
            coins << key << coin;
            ++info.coins;
            if (file) *file << uint8_t{1} << key << coin;
        }
        info.coins_hash = coins.GetHash();
        info.commitment = Commitment(info.coins_hash, ledger);
        if (file) {
            *file << uint8_t{0} << info.coins << info.coins_hash << ledger << info.commitment << info.accounts;
            if (!file->Commit() || file->fclose() != 0) throw std::ios_base::failure("cannot finish the file");
            file.reset();
            if (!RenameOver(temp, *path)) throw std::ios_base::failure("cannot rename the file");
        }
    } catch (const std::exception& e) {
        LogError("Balance list: writing %s failed: %s", fs::PathToString(temp), e.what());
        if (file) file->fclose();
        file.reset();
        if (path) fs::remove(temp);
        return std::nullopt;
    }
    return info;
}

std::optional<ListInfo> ReadList(const fs::path& path, const std::function<bool(const COutPoint&, const Coin&)>& take)
{
    AutoFile file{fsbridge::fopen(path, "rb")};
    if (file.IsNull()) return std::nullopt;
    ListInfo info;
    try {
        unsigned char magic[6];
        uint8_t version;
        file >> std::span<unsigned char>{magic} >> version;
        if (std::memcmp(magic, FILE_MAGIC, sizeof(magic)) != 0 || version != FILE_VERSION) return std::nullopt;
        file >> info.base_hash >> info.base_height;
        HashWriter coins;
        uint64_t count{0};
        for (uint8_t more; file >> more, more == 1;) {
            COutPoint key;
            Coin coin;
            file >> key >> coin;
            coins << key << coin;
            ++count;
            if (take && !take(key, coin)) return std::nullopt;
        }
        file >> info.coins >> info.coins_hash >> info.ledger >> info.commitment >> info.accounts;
        if (count != info.coins || coins.GetHash() != info.coins_hash || Commitment(info.coins_hash, info.ledger) != info.commitment) return std::nullopt;
    } catch (const std::exception& e) {
        LogError("Balance list: %s cannot be read: %s", fs::PathToString(path), e.what());
        return std::nullopt;
    }
    return info;
}

} // namespace gembal
