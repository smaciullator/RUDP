//! Utility NAT: dai mapping osservati si deduce l'algoritmo di allocazione delle porte e si
//! generano i candidati successivi. Su un NAT simmetrico la porta predetta e' l'unico modo per
//! raggiungere il peer; su un cone NAT basta il primo candidato.
//!
//! Porting di `RUDP/Utilities/NATUtilities.cs` + `PeerConnector.ExpandCandidates`.

use std::net::{IpAddr, SocketAddr};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum NatPortAlgorithm {
    /// Una sola porta osservata (o tutte uguali).
    Same,
    /// Porte consecutive crescenti.
    Incremental,
    /// Porte consecutive decrescenti.
    Decremental,
    /// Passo costante > 1.
    Skip,
    /// Nessun pattern riconoscibile.
    Random,
    /// Indirizzi diversi fra loro: nessuna predizione possibile.
    Uncatchable,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct NatPrediction {
    pub algorithm: NatPortAlgorithm,
    pub next_port: u16,
    pub max_interval: u16,
}

/// Stima dell'algoritmo NAT da 1..3 endpoint osservati (ordinati per porta, stesso IP).
pub fn guess_port_algorithm(observed: &[SocketAddr]) -> NatPrediction {
    let ports: Vec<u16> = observed.iter().map(|e| e.port()).collect();
    let none = NatPrediction {
        algorithm: NatPortAlgorithm::Uncatchable,
        next_port: 0,
        max_interval: 1000,
    };

    match ports.len() {
        0 => none,
        1 => NatPrediction {
            algorithm: NatPortAlgorithm::Same,
            next_port: ports[0],
            max_interval: 1000,
        },
        2 => {
            let (p1, p2) = (ports[0], ports[1]);
            if p1 == p2 {
                return NatPrediction {
                    algorithm: NatPortAlgorithm::Same,
                    next_port: p1,
                    max_interval: 1000,
                };
            }
            if p1 + 1 == p2 {
                return NatPrediction {
                    algorithm: NatPortAlgorithm::Incremental,
                    next_port: p2 + 1,
                    max_interval: 1,
                };
            }
            if p2 + 1 == p1 {
                return NatPrediction {
                    algorithm: NatPortAlgorithm::Decremental,
                    next_port: p2.saturating_sub(1),
                    max_interval: 1,
                };
            }
            let interval = p2.abs_diff(p1);
            NatPrediction {
                algorithm: NatPortAlgorithm::Skip,
                next_port: p2.saturating_add(interval),
                max_interval: interval,
            }
        }
        _ => {
            let (p1, p2, p3) = (ports[0], ports[1], ports[2]);
            if p1 == p2 && p2 == p3 {
                return NatPrediction {
                    algorithm: NatPortAlgorithm::Same,
                    next_port: p1,
                    max_interval: 1000,
                };
            }
            if p1 + 1 == p2 && p2 + 1 == p3 {
                return NatPrediction {
                    algorithm: NatPortAlgorithm::Incremental,
                    next_port: p3 + 1,
                    max_interval: 1,
                };
            }
            if p1 == p2 + 1 && p2 == p3 + 1 {
                return NatPrediction {
                    algorithm: NatPortAlgorithm::Decremental,
                    next_port: p2.saturating_sub(1),
                    max_interval: 1,
                };
            }
            let i1 = p2.abs_diff(p1);
            let i2 = p3.abs_diff(p2);
            if i1 == i2 {
                NatPrediction {
                    algorithm: NatPortAlgorithm::Skip,
                    next_port: p3.saturating_add(i1),
                    max_interval: i1,
                }
            } else {
                NatPrediction {
                    algorithm: NatPortAlgorithm::Random,
                    next_port: p1,
                    max_interval: i1.max(i2),
                }
            }
        }
    }
}

/// Candidati diretti + predizione: per IP con >= 2 osservazioni si provano le porte successive,
/// con passo `interval` quando l'algoritmo e' `Skip`.
pub fn expand_candidates(announced: &[SocketAddr]) -> Vec<SocketAddr> {
    let mut direct: Vec<SocketAddr> = Vec::new();
    for ep in announced {
        if !direct.contains(ep) {
            direct.push(*ep);
        }
    }

    let mut result = direct.clone();
    let mut by_ip: Vec<(IpAddr, Vec<SocketAddr>)> = Vec::new();
    for ep in &direct {
        match by_ip.iter_mut().find(|(ip, _)| *ip == ep.ip()) {
            Some((_, list)) => list.push(*ep),
            None => by_ip.push((ep.ip(), vec![*ep])),
        }
    }

    for (ip, mut group) in by_ip {
        if group.len() < 2 {
            continue;
        }
        group.sort_by_key(|e| e.port());
        let prediction = guess_port_algorithm(&group);
        if prediction.next_port == 0 {
            continue;
        }

        let predicted: Vec<u16> = if prediction.algorithm == NatPortAlgorithm::Skip {
            (0..3)
                .map(|i| {
                    prediction
                        .next_port
                        .saturating_add(i * prediction.max_interval)
                })
                .collect()
        } else {
            (0..3)
                .map(|i| prediction.next_port.saturating_add(i))
                .collect()
        };

        for port in predicted {
            if port == 0 {
                continue;
            }
            let candidate = SocketAddr::new(ip, port);
            if !result.contains(&candidate) {
                result.push(candidate);
            }
        }
    }

    result
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::net::Ipv4Addr;

    fn addr(port: u16) -> SocketAddr {
        SocketAddr::from((Ipv4Addr::new(10, 0, 0, 1), port))
    }

    #[test]
    fn detects_algorithms() {
        assert_eq!(
            guess_port_algorithm(&[addr(4000), addr(4000), addr(4000)]).algorithm,
            NatPortAlgorithm::Same
        );
        assert_eq!(
            guess_port_algorithm(&[addr(4000), addr(4001), addr(4002)]).algorithm,
            NatPortAlgorithm::Incremental
        );
        assert_eq!(
            guess_port_algorithm(&[addr(4002), addr(4001), addr(4000)]).algorithm,
            NatPortAlgorithm::Decremental
        );
        let skip = guess_port_algorithm(&[addr(4000), addr(4010), addr(4020)]);
        assert_eq!(skip.algorithm, NatPortAlgorithm::Skip);
        assert_eq!(skip.next_port, 4030);
        assert_eq!(
            guess_port_algorithm(&[addr(4000), addr(4010), addr(4035)]).algorithm,
            NatPortAlgorithm::Random
        );
    }

    #[test]
    fn expands_with_predicted_ports() {
        let candidates = expand_candidates(&[addr(4000), addr(4001)]);
        assert!(candidates.contains(&addr(4002)));
        assert!(candidates.contains(&addr(4003)));
        assert!(candidates.contains(&addr(4004)));

        let skip = expand_candidates(&[addr(5000), addr(5100)]);
        assert!(skip.contains(&addr(5200)));
        assert!(skip.contains(&addr(5300)));
    }

    #[test]
    fn single_candidate_is_not_expanded() {
        assert_eq!(expand_candidates(&[addr(4000)]), vec![addr(4000)]);
    }
}
