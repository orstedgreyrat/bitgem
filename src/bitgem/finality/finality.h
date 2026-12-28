// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

#ifndef BITGEM_FINALITY_FINALITY_H
#define BITGEM_FINALITY_FINALITY_H

#include <arith_uint256.h>
#include <consensus/amount.h>
#include <serialize.h>
#include <uint256.h>

#include <array>
#include <cstdint>
#include <limits>
#include <map>
#include <optional>
#include <set>
#include <span>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

/**
 * Final blocks sealed by coin owners (docs/FINALITY.md).
 *
 * Holders lock GEM in tickets and delegate them to validators. Every
 * CHECKPOINT_INTERVAL blocks the active validators (at most MAX_ACTIVE) sign
 * the checkpoint's block hash; when signers hold two thirds of the active
 * weight, the checkpoint is final. No GEM is ever burnt: a validator that
 * signs twice is removed and loses only its unpaid reward. A validator that
 * redeems its bond before the end of its lock pays 5% of it to the others.
 *
 * This class is the bookkeeping only; bitgem/finality/chain.h reads it from
 * blocks.
 */
namespace gemfinal {

inline constexpr CAmount TICKET_PRICE{100 * COIN};
inline constexpr CAmount MIN_BOND{10'000 * COIN};
inline constexpr int MAX_COMMISSION_BP{1000};    //!< 10%
inline constexpr int CAP_BP{500};                //!< 5% of all weight per validator
inline constexpr int CHECKPOINT_INTERVAL{12};    //!< one hour
inline constexpr int WAIT_BLOCKS{288};           //!< one day before new stake counts
inline constexpr int RELEASE_BLOCKS{2016};       //!< 7 days, also the time for evidence
inline constexpr int MIN_BOND_LOCK{8640};        //!< a bond is locked at least 30 days
/** Lock times of a bond: 30 days, 6 months, 1 year. */
inline constexpr std::array<int, 3> BOND_BLOCKS{8640, 51840, 105120};
inline constexpr std::array<int, 3> BOND_DAYS{30, 180, 365};
/** Weight of an open bond per 100 GEM and lock time, in tenths: x1.5, x3, x4. The first kind of bond counts x1. */
inline constexpr std::array<int64_t, 3> BOND_WEIGHT_TENTHS{15, 30, 40};
inline constexpr int MINING_BLOCKS{2016};        //!< 7 days: a validator counts only when it was paid by mining within them
inline constexpr int EARLY_PENALTY_PCT{5};       //!< of the bond, for redeeming before the end of the lock
inline constexpr size_t MAX_ACTIVE{100};
inline constexpr int START_SHARE_BP{500};        //!< 5% of the mined GEM locked
inline constexpr int64_t START_TICKETS{1000};
inline constexpr int REWARD_SHARE_PCT{10};       //!< of the block reward
/** Once a day a validator's reward is paid to the address its bond names for that, but not that of the last PAYOUT_HOLD_DAYS days: as long as
 *  a proof of signing twice can still come (RELEASE_BLOCKS), there is something to lose. */
inline constexpr int PAYOUT_BLOCKS{288};
inline constexpr size_t PAYOUT_HOLD_DAYS{7};
inline constexpr CAmount MIN_PAYOUT{COIN};       //!< less than this waits for the next day

enum class Lock : uint8_t { DAYS_7, DAYS_30, MONTHS_3, MONTHS_6 };
inline constexpr std::array<int, 4> LOCK_BLOCKS{2016, 8640, 25920, 51840};
/** Weight of one ticket per lock time, in tenths: x1, x1.5, x2, x3. */
inline constexpr std::array<int64_t, 4> WEIGHT_TENTHS{10, 15, 20, 30};

using Id = uint256;

/**
 * Who owns a ticket or a bond, or gets a reward: the SHA256 of an ML-DSA-44 public key (gem1z...), or of the two public
 * keys of a vault (gem2z..., docs/VAULT.md). In records and in the saved ledger the kind is a high bit of a byte
 * that is small otherwise, so everything without a vault is written as before there were vaults.
 */
struct Owner {
    uint256 key;
    bool vault{false};

    Owner() = default;
    Owner(const uint256& k, bool v = false) : key{k}, vault{v} {} // NOLINT(google-explicit-constructor)
    int WitnessVersion() const { return vault ? 5 : 2; }
    friend bool operator==(const Owner&, const Owner&) = default;
    friend bool operator<(const Owner& a, const Owner& b) { return a.vault != b.vault ? b.vault : a.key < b.key; }
};
/** In the byte with the lock time of a ticket or a bond: its owner is a vault. */
inline constexpr uint8_t OWNER_IS_VAULT{0x80};
/** In the byte with the lock time of a bond: its reward goes to a vault. */
inline constexpr uint8_t PAYEE_IS_VAULT{0x40};
/** The byte with the lock time of an open bond. */
inline uint8_t PeriodByte(uint8_t period, const Owner& owner, const Owner& payee)
{
    return period | (owner.vault ? OWNER_IS_VAULT : 0) | (payee.vault ? PAYEE_IS_VAULT : 0);
}

struct Ticket {
    Id id;                  //!< the locking output
    Owner owner;
    CAmount amount{0};      //!< a whole number of tickets
    Lock lock{Lock::DAYS_7};
    int height{0};          //!< block that holds it
    int end{0};             //!< height from which it can be spent
    Id validator;           //!< delegated to; null for none
    // Bookkeeping.
    bool counting{false};
    Id counted_with;        //!< validator its weight is added to while counting
    arith_uint256 snapshot; //!< that validator's reward total when it started counting
    CAmount earned{0};      //!< reward settled so far, paid with the GEM
    bool released{false};

    template <typename Stream> void Serialize(Stream& s) const
    {
        s << id << owner.key << amount << uint8_t(uint8_t(lock) | (owner.vault ? OWNER_IS_VAULT : 0)) << height << end << validator << counting << counted_with << ArithToUint256(snapshot) << earned << released;
    }
    template <typename Stream> void Unserialize(Stream& s)
    {
        uint8_t l; uint256 snap;
        s >> id >> owner.key >> amount >> l >> height >> end >> validator >> counting >> counted_with >> snap >> earned >> released;
        owner.vault = l & OWNER_IS_VAULT;
        lock = Lock(l & ~OWNER_IS_VAULT); snapshot = UintToArith256(snap);
    }
};

struct Validator {
    Id id;                  //!< SHA256 of the validator's public key
    Owner owner;            //!< of the bond
    Owner payee;            //!< gets the daily reward of an open bond
    Id bond_output;
    CAmount bond{0};
    int commission_bp{0};
    int height{0};          //!< block that holds the bond
    int end{0};             //!< the bond can be spent from here; it seals until RELEASE_BLOCKS before
    bool removed{false};    //!< signed twice
    bool released{false};
    CAmount earned{0};      //!< own reward, unpaid until the bond is spent
    int64_t delegated{0};   //!< weight of tickets counting with it
    arith_uint256 reward_per_weight; //!< delegators' reward total, << 64
    int64_t signed_count{0};
    int64_t missed_count{0};
    // An open bond (Kind::OPEN_BOND) can be redeemed at any time; the first kind only had a fixed end.
    bool open{false};
    uint8_t period{0};      //!< index in BOND_BLOCKS
    bool renew{false};      //!< at the end, lock again for the same time
    int exit{0};            //!< block with the order to redeem, 0 for none; it can be spent RELEASE_BLOCKS later
    int mined{0};           //!< newest block since the bond whose coinbase pays the owner
    CAmount penalty{0};     //!< taken from the bond when it is spent, for the next final checkpoint
    std::array<CAmount, PAYOUT_HOLD_DAYS> recent{}; //!< the part of `earned` that is held, by day, today first
    CAmount paid{0};        //!< reward that was paid to `payee` so far
    CAmount added{0};       //!< the part of `bond` that was added within the last WAIT_BLOCKS and does not count yet
    int added_at{0};        //!< block that holds the bond since GEM were added to it, 0 for never

    /** The part of the reward that the next payout day may pay. */
    CAmount Payable() const
    {
        CAmount held{0};
        for (const CAmount day : recent) held += day;
        return earned - held;
    }

    /** Height from which the bond can be spent, or nothing while that is not known. */
    std::optional<int> SpendFrom() const
    {
        if (!open) return end;
        if (exit == 0) return std::nullopt;
        return exit + RELEASE_BLOCKS;
    }

    template <typename Stream> void Serialize(Stream& s) const
    {
        s << id << owner.key << bond_output << bond << commission_bp << height << end << removed << released << earned << delegated << ArithToUint256(reward_per_weight) << signed_count << missed_count << open << PeriodByte(period, owner, payee) << renew << exit << mined << penalty << paid << payee.key << added << added_at;
        for (const CAmount day : recent) s << day;
    }
    template <typename Stream> void Unserialize(Stream& s)
    {
        uint256 r;
        s >> id >> owner.key >> bond_output >> bond >> commission_bp >> height >> end >> removed >> released >> earned >> delegated >> r >> signed_count >> missed_count >> open >> period >> renew >> exit >> mined >> penalty >> paid >> payee.key >> added >> added_at;
        for (CAmount& day : recent) s >> day;
        owner.vault = period & OWNER_IS_VAULT;
        payee.vault = period & PAYEE_IS_VAULT;
        period &= ~(OWNER_IS_VAULT | PAYEE_IS_VAULT);
        reward_per_weight = UintToArith256(r);
    }
};

/** Message a validator signs for a checkpoint. */
std::vector<unsigned char> SealMessage(int height, const uint256& block_hash);
/** Message a validator key signs to accept a bond. */
std::vector<unsigned char> BondMessage(const uint256& owner, int commission_bp, int end);
/** Message a validator key signs to accept an open bond. */
std::vector<unsigned char> OpenBondMessage(const Owner& owner, const Owner& payee, int commission_bp, uint8_t period, bool renew);
/** Message a validator key signs to choose its name. `count` grows with every change, so an old name cannot be put back by others. */
std::vector<unsigned char> NameMessage(uint32_t count, std::string_view name);
/** Longest validator name. */
inline constexpr size_t MAX_NAME{24};
/** A name people can read and cannot confuse by odd letters: 1 to 24 of A-Z, a-z, 0-9, space and dash, with a letter or
 *  digit at both ends and no two spaces or dashes in a row. An empty name takes the name away. */
bool IsValidName(std::string_view name);
/** SHA256 of a public key: a validator's id, and an owner hash. */
uint256 KeyHash(std::span<const unsigned char> public_key);

class Ledger
{
public:
    // Stake. Each returns false when the rules refuse it.
    bool AddValidator(const Id& id, const uint256& owner, const Id& bond_output, CAmount bond, int commission_bp, int height, int end);
    /** A bond locked for BOND_BLOCKS[period], which its owner may redeem at any time. The daily reward goes to `payee`. */
    bool AddOpenValidator(const Id& id, const Owner& owner, const Owner& payee, const Id& bond_output, CAmount bond, int commission_bp, int height, uint8_t period, bool renew);
    /**
     * The bond moves to a new output with at least one ticket price more. What was added counts from the first checkpoint
     * WAIT_BLOCKS later, and the whole bond is locked again for its lock time from this height: otherwise GEM added
     * shortly before the end would earn the weight of a long lock. A bond that is being redeemed only grows, without
     * any other effect, so that a transaction that was valid once stays valid.
     */
    bool AddToBond(const Id& validator, const Id& output, CAmount bond, int height);
    /** Whether an open bond is locked again at its end. It can be stopped until RELEASE_BLOCKS before the end. */
    bool SetRenew(const Id& validator, bool renew, int height);
    /** The coinbase of the block at this height pays these keys: a validator has to be a miner, alone or in a pool. */
    void Mined(const std::set<Owner>& owners, int height);
    /**
     * The owner wants the bond back. It stops counting at the next checkpoint
     * and can be spent RELEASE_BLOCKS later. Before the end of its lock this
     * costs EARLY_PENALTY_PCT of the bond. It cannot be undone.
     */
    bool Redeem(const Id& validator, int height);
    /** Whether a transaction in a block at this height may spend the output, as far as bonds are concerned. */
    bool MaySpend(const Id& output, int height) const;
    /** Locks open bonds again whose lock ends at this height and that want it. */
    void Renew(int height);
    bool AddTicket(const Id& id, const Owner& owner, CAmount amount, Lock lock, int height, int end, const Id& validator);
    /**
     * Give a validator a name. One name belongs to one validator, the first that asked for it; capitals, spaces and dashes
     * do not make another name. Names only help people to choose: they change no vote, reward or block.
     */
    bool SetName(const Id& validator, uint32_t count, std::string_view name);
    /** Whether another validator has this name. */
    bool NameTaken(const Id& validator, std::string_view name) const;
    /** The name of a validator, empty for none. */
    std::string NameOf(const Id& validator) const;
    /** The count that its next name record needs. */
    uint32_t NextNameCount(const Id& validator) const;
    /** Move a ticket to another validator; counts from the next checkpoint. */
    bool Delegate(const Id& ticket, const Id& validator);
    /** A ticket or bond output is spent: its reward, which the spending transaction may add to its outputs, less the penalty of an early bond (so it can be below zero). */
    CAmount Release(const Id& output, int height);
    /** What the block at this height pays: the payees of bonds and their amounts, in the order of the validators. Empty but once a day. */
    std::vector<std::pair<Owner, CAmount>> Payouts(int height) const;
    /** Takes these payouts from the ledger and begins a new day. Called for every block, before anything else in it. */
    void PayOut(int height);
    /** Reward that spending this output would release now, without spending it. */
    CAmount RewardOf(const Id& output) const;

    /**
     * Bring the weights up to date for the checkpoint at this height: tickets
     * whose lock ended stop counting, tickets past the waiting day start.
     * Returns the active set, heaviest first.
     */
    std::vector<Id> Prepare(int height);
    /** Weight a validator counts for, after the cap. */
    int64_t CountedWeight(const Id& validator) const;
    /** Total weight of the validators that may be active, before the cap. */
    int64_t TotalWeight() const { return m_total; }
    /** For wallets: whether more weight would take a validator over the 5% cap. */
    bool WouldPassCap(const Id& validator, int64_t weight) const;
    /** Whether final blocks take effect (5% of mined GEM, 1,000 tickets). */
    bool Started(CAmount mined) const;

    enum class SealResult { ACCEPTED, BAD_SIGNATURE, NOT_ACTIVE, NOT_CHECKPOINT, DUPLICATE, SIGNED_TWICE };
    /** A seal from an active validator. Signing two blocks removes it. */
    SealResult AddSeal(int height, const uint256& block_hash, std::span<const unsigned char> public_key, std::span<const unsigned char> signature);
    /** Two seals of one validator for one checkpoint, found up to 7 days later. */
    bool ProveDoubleSeal(int seal_height, std::span<const unsigned char> public_key, const uint256& hash_a, std::span<const unsigned char> sig_a,
                         const uint256& hash_b, std::span<const unsigned char> sig_b, int height);
    /**
     * Close the prepared checkpoint: if signers of `block_hash` hold two
     * thirds of the active weight and final blocks have started, the block is
     * final and `reward` goes to the signers. Otherwise it is not created.
     */
    std::optional<uint256> Finalize(int height, const uint256& block_hash, CAmount reward, CAmount mined);

    std::optional<uint256> FinalAt(int height) const;
    /** The newest final checkpoint. */
    std::optional<std::pair<int, uint256>> LastFinal() const;
    int PreparedHeight() const { return m_active_height; }
    /** Weight of a validator's own bond, without what was added lately. */
    static int64_t BondWeight(const Validator& v);
    const std::vector<Id>& Active() const { return m_active; }
    const Validator* GetValidator(const Id& id) const;
    /** The key signed two blocks at once: it can never have a bond again. */
    bool IsBarred(const Id& id) const { return m_barred.contains(id); }
    const Ticket* GetTicket(const Id& id) const;
    const std::map<Id, Validator>& Validators() const { return m_validators; }
    const std::map<Id, Ticket>& Tickets() const { return m_tickets; }
    /** Whether a validator already sealed the prepared checkpoint. */
    bool HasSealed(const Id& validator) const { return m_seals.contains(validator); }
    /** Reward a ticket has earned so far. */
    CAmount TicketReward(const Id& id) const;
    /** Reward that was never created (no seal, or forfeited). */
    CAmount Unminted() const { return m_unminted; }
    void AddUnminted(CAmount amount) { m_unminted += amount; }
    /** Tickets needed to start; the rules say START_TICKETS, regtest tests may use fewer. */
    void SetStartTickets(int64_t n) { m_start_tickets = n; }
    /** First height with open bonds. */
    void SetOpenBondHeight(int height) { m_open_bond_height = height; }
    int OpenBondHeight() const { return m_open_bond_height; }
    /** First height at which a vault can own tickets and bonds and get rewards. Not saved: every user of a ledger sets it. */
    void SetVaultHeight(int height) { m_vault_height = height; }
    /** Penalties that the next final checkpoint pays to its signers and their tickets. */
    CAmount Pot() const { return m_pot; }

    /** All of the ledger, for the monthly balance list (bitgem/consensus/balances.h). */
    SERIALIZE_METHODS(Ledger, obj)
    {
        READWRITE(obj.m_validators, obj.m_tickets, obj.m_bonds, obj.m_barred, obj.m_active, obj.m_active_height, obj.m_total, obj.m_seals, obj.m_final, obj.m_unminted, obj.m_start_tickets, obj.m_open_bond_height, obj.m_pot);
    }

private:
    void StartCounting(Ticket& t);
    void StopCounting(Ticket& t);
    void Remove(Validator& v);
    static int64_t Weight(const Ticket& t);
    int64_t RawWeight(const Validator& v) const { return BondWeight(v) + v.delegated; }

    std::map<Id, Validator> m_validators;
    std::map<Id, Ticket> m_tickets;
    std::map<Id, Id> m_bonds;                    //!< bond output -> validator
    std::set<Id> m_barred;                       //!< keys that signed twice
    std::vector<Id> m_active;                    //!< of the prepared checkpoint
    int m_active_height{-1};
    int64_t m_total{0};
    std::map<Id, uint256> m_seals;               //!< of the prepared checkpoint: validator -> block
    std::map<int, uint256> m_final;
    CAmount m_unminted{0};
    int64_t m_start_tickets{START_TICKETS};
    int m_open_bond_height{0};
    int m_vault_height{std::numeric_limits<int>::max()};
    CAmount m_pot{0};
    //! Names with their count. Not serialized: the ledger's hash is in blocks, and names are no rule. A node that started
    //! from a balance list knows the names given after it.
    std::map<Id, std::pair<uint32_t, std::string>> m_names;
};

} // namespace gemfinal

#endif // BITGEM_FINALITY_FINALITY_H
